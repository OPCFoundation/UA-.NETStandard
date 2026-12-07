<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Onboard a device with registrar push

[Device onboarding guide](Onboarding.md) | [Registrar setup](OnboardingRegistrar.md) | [Device setup](OnboardingDevice.md)

`DeviceRegistrarPushProcessor` supplies the registrar's generated-client
operation sequence. It validates the actual device peer and tickets, records
the policy-selected application in the shared GDS database, and checks persisted
software approval before requesting a CSR or changing credentials. It writes
the complete trust list and applies that change first: application-group
`UpdateCertificate` validates against committed issuer stores, not the
registrar's supplied issuer argument. Trust application can close the first
channel, so certificate transfer uses a new connection pinned to the same
device peer and rechecks software approval. After certificate application, a
third connection proves the exact installed certificate before confirming the
lifecycle transition. A transport failure leaves the retained
request and pending certificate available for explicit recovery; the scheduler
does not repeat an uncertain operation automatically.

`AddDeviceRegistrarPushConnections` accepts either an initialized
`ApplicationConfiguration` or a configuration factory resolved from the owning
service provider. The factory overload lets an asynchronously initialized host
select its configuration without constructing a second container or blocking on
initialization. Complete configuration initialization before resolving the push
provider; resolution creates no session, and target selection still runs for
each new connection. Both overloads reject automatic certificate acceptance.
The connected push-registrar sample uses the factory overload.

## Enforce singleton restrictions

When the device reports `IsSingleton`, the processor records a restriction in
the shared lifecycle before issuance or credential promotion. The restriction
survives identity refresh, software approval, certificate replacement and
restart; a later `IsSingleton = false` response does not remove it. Its
certificate can access its own application, but cannot register or configure
other applications even when the host's per-application policy approves.
Existing managed-application relations remain recorded without granting access.
Custom lifecycle providers must implement
`IDeviceRegistrarApplicationScopeLifecycle`; managed-application operations
return `BadNotSupported` when that capability is unavailable.

The filesystem lifecycle checkpoint includes this restriction in version 2.
Version 1 checkpoints have no application-scope evidence, so their devices load
with managed-application access prohibited. Loading does not rewrite the file;
the next successful mutation publishes version 2. A host must review legacy
device scope rather than infer unrestricted DCA privilege from missing evidence.

`AddDeviceRegistrarPushConnections` selects
`SessionDeviceRegistrarPushConnectionProvider`, which creates a fresh session
through the existing `ISessionFactory` for each attempt and installed-certificate
proof. The host supplies a target selector returning a `DeviceRegistrarPushTarget`
with an authorized encrypted endpoint, registrar user identity and
namespace-URI-based model addresses. The adapter enables domain checking,
rejects automatic acceptance of untrusted certificates, and checks the actual
transport leaf against the expected installed certificate. Discovery certificate
bytes cannot satisfy that check. The host must configure the initial
manufacturer or device trust before connecting; signed-ticket admission remains
the processor's separate authorization step. Disposing a connection closes only
its freshly created session. Close and disposal failures are retained.

`AddDeviceRegistrarPushEnrollments` selects
`SecretStoreDeviceRegistrarPushEnrollmentProvider` on the GDS builder and binds
it to that host's actual `ApplicationsNodeManager`. It retains the validated
signed ticket envelopes, device-generated CSR and namespace-URI request
identifiers through the explicitly selected `ISecretStore`. The provider uses
the existing GDS authority, approval queue and immutable issuance receipt store;
it does not create another authority or fabricate a device-authenticated pull
request. Local certificate requests and deliveries use the GDS audit reporter.

## Retain enrollment evidence

The host must configure the shared lifecycle and issuance receipt store before
starting the GDS. Exactly one provider instance may own a journal scope across
all processes, and the secret store must publish each complete value durably
before returning. `InMemorySecretStore` cannot provide restart durability.
Software approval and DCA ownership are checked before CSR creation, request
submission and issuance publication. Automatic certificate-request approval
follows the existing GDS setting; it does not approve device software.

The provider records an uncertain transition before asking the device to create
a CSR or inserting a certificate request. If the operation succeeds but its
following journal write fails, a subsequent attempt stops instead of generating
another key or submitting another request. A trusted host can use `RecoverAsync`
with independently recovered original CSR evidence. Recovery after queue
insertion also requires the original unaccepted request identifier, whose CSR,
group and type must match the journal. Recovery cannot replace a completed
enrollment or clear an uncertain transition to start another request.

`FindRequestAsync` exposes a retained request identifier for administrative
approval. It returns a null `NodeId` before request retention; an uncertain
insertion must be resolved from the original GDS request database. A retained
request resumes through the same receipt even when GDS accepted it before the
final enrollment journal write failed. If an accepted request has no retained
receipt, processing stops without issuing another certificate.

Enrollment evidence retains the original device-generated CSR. Before uploading
trust or promoting an installed peer, the processor verifies its signature,
application URI and requested key profile, then matches its public key and
algorithm parameters to the retained issued certificate. A matching request
identifier and group/type labels cannot substitute for that key comparison.
Missing or substituted signing evidence rejects recovery without changing the
pending credential or requesting another device key.

On an existing `IGdsServerBuilder` named `gds`, select the existing authority and
certificate type, then register the connection provider and processor:

```csharp
gds.AddDeviceRegistrarPushEnrollments(
    "registrar-push",
    Opc.Ua.Gds.ObjectIds.Directory_CertificateGroups_DefaultApplicationGroup,
    ObjectTypeIds.RsaSha256ApplicationCertificateType);
services.AddDeviceRegistrarPushConnections(configuration, selectTarget);
services.AddFileSystemDeviceRegistrarPushWorkStore(pushWorkCheckpointPath, fileSystem);
services.AddDeviceRegistrarPush(capacity: 32);
```

Direct hosts can construct `SecretStoreDeviceRegistrarPushEnrollmentProvider`
with their initialized `ApplicationsNodeManager` and register that instance as
`IDeviceRegistrarPushEnrollmentProvider`.

A secure channel to the issued DCA certificate proves only that certificate.
Part 21 §4.3.3 also counts the TrustList as part of application setup, and the
TrustList can change after the registrar applied it. When the DCA already
presents the issued certificate, the processor reads its TrustList and writes
the retained TrustList only when it differs; it does not request another
certificate. The processor confirms the credential only on a new connection,
after that connection has read back the intended TrustList. A device that
reports any other TrustList leaves the credential pending with
`BadInvalidState`.

## Provision managed applications

After the processor confirms the installed DCA credential of a non-singleton
device, it provisions managed applications through the same proven session.
It browses `ApplicationConfigurationType` instances below the device object
and in the standard `ManagedApplications` folder, then reads each instance's
`ApplicationUri`, `ProductUri` and `ApplicationType`. When the optional
`ApplicationNames` property is absent or empty, the `ApplicationUri` becomes
the registered name. An instance that reports the DCA's own `ApplicationUri`
is skipped.

The managed `ApplicationConfiguration` model does not provide discovery URLs,
but the shared GDS database requires them for Server records. For `Server` and
`ClientAndServer` applications, the host must register an
`IDeviceRegistrarManagedApplicationProvider`. For each application URI it
supplies the authoritative discovery URLs, currently installed leaf
certificate, selected `ConfiguredEndpoint`, selected `IUserIdentity` and
nonempty `ServerCapabilities`. Capability identifiers come from the application
owner, not discovery; a missing or blank value rejects provisioning before
registration. The host must select the standard unknown-capability identifier
explicitly if it cannot identify any supported capability.
The host can also set `CertificateTypeId` for that application. If it leaves
the identifier null, push uses the registrar connection's configured type.
This rule also applies to Client applications. Without a metadata provider,
a Client uses the configured default; a configured provider returning no target
is a configuration error, not permission to fall back.
Before creating a signing request, push checks that the selected type appears
in the application's `DefaultApplicationGroup.CertificateTypes`; it does not
silently choose another type. A host can therefore provision applications
that support different certificate types while keeping the selection under
operator policy. The OnboardingRegistrar sample accepts an optional
`--managedApplicationCertificateTypeId` expanded NodeId for its configured
managed application.
The standard enrollment provider implements
`IDeviceRegistrarPushCertificateEnrollmentProvider` to route that selected type
to the existing GDS authority. A custom provider implementing only the original
enrollment interface can serve the configured default; a nondefault selection
is rejected before registration or CSR creation.
Before saving a new enrollment journal or invoking the device's CSR callback,
the standard provider also checks the selected type against its local authority.

The enrollment journal retains the original selected type and certificate group.
Recovery validates the original CSR and request against those retained values,
even if the configured default has changed. A subsequent attempt selecting a
different type is rejected rather than starting another enrollment. The journal
format remains version 1; an older implementation can resume it only when its
configured type matches the retained selection. The connection default and
enrollment-provider default remain separate host configuration values.
The processor uses the model's application identity and type; it does not let
the provider replace them. Discovery URLs identify DiscoveryEndpoints; the
selected connection endpoint URL can differ from them (Part 4 §7.2 and
§5.5.4). Both must be absolute URLs, and the selected endpoint's application URI
must match the model.
The processor resolves and snapshots this metadata before application
authorization so `CanManageAsync` sees the same `DiscoveryUrls` and
`ServerCapabilities` that registration would use. Authorization still precedes
certificate verification and GDS registry lookup.
The processor and verifier copy the standard endpoint, application, user-token
and quota fields into owned instances without using provider `Clone()`
overrides. Plain endpoint names retain their locale and text. Deferred
translation metadata is currently rejected rather than discarded; support
depends on the shared `LocalizedText` safe-copy contract. Selected token-policy
index, binary-encoding support, reverse-connect settings and XML extensions are
copied. Retained discovery endpoint lists are detached and preserved for the
session's comparison with the endpoints returned by CreateSession, without
rediscovery. Embedded endpoint identities are rejected rather than silently
dropped. The selected authentication identity
remains host-owned.
The default channel verifier rejects an enabled reverse-connect target before
session creation; copying those settings does not make its forward-session
factory overload use reverse transport. Such a target requires a host-provided
channel verifier using the existing reverse-connect session-factory overload.

## Verify the selected channel

The host also registers a channel verifier with an initialized client
`ApplicationConfiguration`. The onboarding verifier supports UA-TCP and HTTPS.
HTTPS validates the TLS peer independently from the pinned OPC UA application
certificate and expected application URI:

```csharp
services.AddDeviceRegistrarManagedApplicationProvider(
    provider => provider.GetRequiredService<MyManagedApplicationProvider>());
services.AddDeviceRegistrarManagedApplicationChannelVerifier(
    provider => provider.GetRequiredService<IOpcUaApplicationConfigurationProvider>().Configuration);
```

After per-application authorization succeeds, the verifier opens a fresh
session through the built-in `DefaultSessionFactory` or a factory that
explicitly declares `IPinnedServerCertificateSessionFactory`. It checks the
channel endpoint and certificate against values captured from the host's
selected endpoint before constructing a session. The session must retain that
same channel, and the verifier repeats the endpoint and certificate checks
before opening it with the target user identity. The factory must validate the
signed CreateSession response before sending ActivateSession credentials. On
the initial attempt, the pinned certificate is the provider's installed
certificate; after rotation, it must match the retained GDS issuance receipt
described below. The verifier closes and disposes the session before returning.
This check occurs before the managed application is registered or associated
with the device. The device's DCA peer is checked again after the separate
connection. The processor also requires the managed application's
`GetCertificates` result to report the selected certificate before it reads or
creates the retained signing request.

The verifier supports UA-TCP with `SignAndEncrypt`. The UA-TCP channel is
configured with the selected endpoint certificate, security mode and policy.
Before channel creation returns, the client authenticates the signed
OpenSecureChannel response and checks its sender certificate against the
selected endpoint certificate. This binds the UA-TCP peer to the selected
application certificate before the verifier supplies user credentials.
During session opening, the client also checks the CreateSession response's
server application URI against the URI captured from the selected endpoint.
The verifier opts into this check before opening the session; generic session
opens do not enable it by default.
It rejects a mismatch before sending ActivateSession credentials.

HTTPS requires `Sign` with a non-None security policy. The host can set
`DeviceRegistrarManagedApplicationTarget.HttpsServerCertificate` to an exact TLS
leaf pin; without it, the channel uses operating-system TLS trust and revocation
checking. Both policies retain hostname and validity checks. The channel captures
the policy before its first request, applies it to every TLS handshake, including
replacement pooled connections, and does not follow redirects. An injected HTTP
pipeline cannot bypass this policy.

The TLS certificate may differ from the OPC UA application certificate.
CreateSession must independently prove the pinned application key and return
the expected application URI before ActivateSession sends user credentials.
The TLS terminator is part of the trust boundary and can access transport and
session data. Legacy CreateSession signatures cover the client certificate and
nonce; they do not cryptographically bind the TLS terminator to the application
certificate. Separate TLS validation does not change that limitation
([Part 6 §7.4.1](https://reference.opcfoundation.org/specs/OPC-10000-6/v1.05.07/7.4.1)).

The verifier accepts the exact built-in `DefaultSessionFactory` type or a
factory whose concrete type directly declares
`IPinnedServerCertificateSessionFactory` and whose base types do not declare
that capability. A subclass cannot become capable only by inheriting the
interface from a base factory. A custom factory must establish the selected
channel without the target user identity. For UA-TCP it must authenticate the
signed OpenSecureChannel response and check its sender certificate against the
selected endpoint certificate. For HTTPS it must expose
`IHttpsServerCertificateValidation` and enforce the selected TLS policy on every
handshake. Both transports must enforce the requested security mode and policy
and preserve the selected endpoint and
channel when constructing the session. Before `OpenAsync`, the verifier checks
both `ConfiguredEndpoint.Description` and the transport channel endpoint against
the selection, and checks them again after opening. The session must reject a
changed CreateSession application URI before ActivateSession. Its channel
disposal must tolerate a second call if session cleanup fails. The verifier
rejects a factory that changes the selected endpoint or returns a session
attached to another channel.
The configured `CertificateManager` remains authoritative for transport trust
validation when it runs, including its current policy, auto-accept settings and
host callback. Application-certificate identity binding does not replace
transport-certificate trust validation.

## Apply and confirm changes

After the processor applies the TrustList and issued certificate through the
managed application's standard Part 12 methods, it opens another fresh session
and verifies the issued OPC UA application certificate in the signed
CreateSession response. The host must keep the endpoint, user identity and
client trust configuration valid through both checks. The provider's
certificate value is the initial operator pin. If a process stops after the
managed application has installed the issued certificate but before the final
proof succeeds, a retry reads the current `GetCertificates` value and the
retained enrollment for that device and application. It accepts a different
current value only when it exactly matches the certificate in that enrollment's
GDS issuance receipt, then verifies it in another signed CreateSession response.
It does not obtain a replacement pin from discovery or start another issuance.
A certificate matching neither
the operator pin nor the retained receipt is rejected before the processor
changes the application. This permits recovery when the operator's certificate
file still contains the pre-rotation certificate; the host must still trust the
issued certificate or its issuer. The receipt cannot restore the preceding
certificate, so recovery confirms or reapplies the retained issuance rather
than rolling the application back. Missing providers, invalid discovery or
connection URLs, insecure endpoints, certificate
mismatches, or channel failures reject that application's push. Hosts that do
not register both services cannot provision managed Server or
ClientAndServer applications. The OnboardingRegistrar sample demonstrates a
host provider for one explicitly configured managed application, including its
endpoint, SHA-256 security policy, public certificate and separate user
credentials. See the [push registrar configuration](../samples/Gds/README.md#host-the-connected-push-registrar).

Each application is authorized on its own:
`IDeviceRegistrarApplicationAuthorization` decides before the processor reads
any existing registry entry. The processor then registers the application in
the shared GDS database and associates it with the device. Before it creates
the signing request and before each write to the application, the processor
rechecks the DCA's persisted software approval and the device's recorded
relation to that application. It performs the standard Part 12 sequence on the
application's own `ApplicationConfiguration`: `CreateSigningRequest` for the
default application group, issuance through the registrar's retained push
enrollment, a TrustList write completed with `CloseAndUpdate`, and
`UpdateCertificate`. `CreateSigningRequest` and `UpdateCertificate` pass a null
group, which Part 12 assigns to `DefaultApplicationGroup`.

Before it creates the signing request, the processor reads that group's
`CertificateTypes` and rejects the application with `BadNotSupported` when the
host-selected type—or the registrar's configured default when no type was
selected—is absent.

Part 21 §4.3.3 defines application setup as both the certificate and the
TrustList, so the processor checks each separately. It calls `GetCertificates`
with the resolved `DefaultApplicationGroup` and reads the TrustList file. It
replaces only what differs: an application that holds the issued certificate
with a missing or stale TrustList receives the TrustList alone, and repeating
the push does not replace an installed credential. Each replaced value is read
back before the application counts as provisioned. Part 12 §7.10.8 returns
`CertificateTypeIds` and `Certificates` as parallel arrays; a response whose
arrays differ in length fails with `BadUnknownResponse` and changes nothing.

`ApplyChanges` commits every change queued in the session, so the processor
rechecks approval and the actual peer immediately before each `ApplyChanges`.
Revocation while the device stages a TrustList or certificate therefore leads
to `CancelChanges` instead of activation. When `ApplyChanges` itself fails, the
processor also calls `CancelChanges` and retires the lease before another
application can use it.

## Handle uncertain changes

A failed reply does not prove that nothing was staged. Opening the TrustList
for writing starts a transaction (Part 12 §7.8.2.2), and a device can stage
`CloseAndUpdate` or `UpdateCertificate` and then lose or fail the reply. Any
failure or cancellation of the TrustList transfer, `CloseAndUpdate` or
`UpdateCertificate` therefore leads to `CancelChanges`, followed by lease
retirement; the DCA and managed paths behave the same way. A successful
cancellation or `Bad_NothingToDo` reports the transaction state when
cancellation executes, not completion of the earlier request. A timed-out
request can still stage its changes after cancellation returns. Part 4 §7.32
defines `timeoutHint` as a hint to the server, not a completion barrier, so the
processor never proceeds to another application on that lease after an
uncertain staging or apply result. `CancelChanges` runs without the caller's
cancellation token and has an independent five-second deadline, including when
the transport has no operation timeout. Transports must honor cancellation for
this deadline to release the pending call. With such a transport, a device
that does not reply before the deadline produces a cancellation cleanup error;
the processor retains it with the original failure, then disposes the lease.
A custom transport that ignores cancellation can still prevent that await
from completing; the token does not forcibly abort it. A lease disposal failure
is also retained. `Bad_NothingToDo` adds no cleanup error to the original failure.
The processor accepts a `TimeProvider` for cleanup deadlines; fluent hosting
uses the registered clock when available and otherwise uses the system clock.

A denial or failure before mutation does not stop the processor from trying
other applications. An approval rejection after a completed staging request
can also continue when cancellation succeeds. Uncertain staging or apply
results, failed cancellation, caller cancellation and an invalidated session
stop the loop. Application failures are reported together in one
`AggregateException`. When `CancelChanges` fails, for example on a device
without transaction support, changes may remain queued. The processor reports
the original error and the cleanup error together in a nested
`AggregateException`; it does not assume the device rolled back. It releases
the lease, whose provider must attempt session close and disposal while
retaining any cleanup errors.

Every `IDeviceRegistrarPushConnectionProvider.ConnectAsync` call must create a
fresh session exclusively owned by the returned lease. Custom providers must
not borrow container-owned sessions, share sessions with other callers, or pool
sessions for later attempts. Disposal permanently retires the session even if
close or disposal fails; a retry must create another session. This prevents a
later caller's `ApplyChanges` from committing changes left on a session whose
`CancelChanges` failed. A failed close still leaves remote transaction state
uncertain, but no subsequent lease may use that session. The default provider
already creates and closes dedicated sessions; custom providers must implement
the same ownership contract. Operation, cancellation and lease cleanup errors
are reported together rather than replacing one another.

A singleton device provisions no managed applications, regardless of host
policy. The sample's optional managed-application configuration applies only to
the explicitly selected application on a non-singleton device.

The processor does not update `ConfigurationFile` contents with
`CloseAndUpdate` and `ConfirmUpdate`. That optional Part 12 transaction is
separate from Part 21 certificate and trust provisioning. `GetCertificates`
is optional in Part 12, but the processor needs it as evidence: a device
without it fails the push with the device's status.
Even with it, the result shows what the application reports; the separate
secure-channel check is required to prove the certificate actually presented
by a managed Server.

## Register push services

`AddDeviceRegistrarPush` selects one processor and a host-owned queue backed by
the explicitly registered work store; register both before
`AddDeviceRegistrarRuntime`. Retained work distinguishes pending announcements
from interrupted attempts that require reconciliation. The device-side installer below supplies local
credential activation and reset, and the standard push methods bind the security
transition and transaction-completion providers. Connected recovery fixtures
are present; their execution status is tracked separately.

The processor also serializes direct calls through installed-certificate proof,
so a second call cannot replace the first attempt's pending device key or trust
transaction. Cancellation while waiting does not contact the device. Direct
owners must stop new work and await active attempts before disposing the
processor. Hosts must stop the scheduler before disposing its service provider.

`ProvideIdentities` requires an authenticated SecureChannel, as specified by
[Part 21 §9.2.3](https://reference.opcfoundation.org/specs/OPC-10000-21/v1.05.04/9.2.3).
It records a candidate identity and returns the shared certificate-manager
application identifier; supplying certificate bytes does not prove possession
of their private key. The hosted GDS resolves an optional
`IDeviceRegistrarCertificateAuthorization` registration and installs it on
`ApplicationsNodeManager` before loading the address space. A direct host sets
`DeviceRegistrarCertificateAuthorization` on its manager at the same stage.
The asynchronous new-key, signing-request and completion handlers check the
selected channel certificate, software approval and persisted application
ownership. Managed applications also require the stored protocol and current
host permission; a known device's denial cannot fall back to a GDS administrator
role. Applications outside the onboarding lifecycle retain the existing GDS
authorization. Method-level admission does not grant a global GDS role.

## Persist issuance receipts

Onboarding `FinishRequest` requires an `ICertificateRequestIssuanceStore`;
without one, completion returns `BadConfigurationError` before issuing a
certificate. The hosted GDS resolves this service from DI, while a direct host
sets `ApplicationsNodeManager.CertificateRequestIssuanceStore` before startup.
The receipt binds the application and request identifiers to the configured
certificate group, type, certificate, private-key output and issuer chain.
The handler retains this material before publishing a pending DCA credential.
While the request remains approved, a retry reuses that material rather than
generating a different key or certificate.

The receipt provider's `GetOrCreateAsync` contract includes exclusive creation
and complete publication before returning. All writers sharing its storage
must observe that contract: a second writer cannot invoke a competing issuance
factory for the same application and request. A distributed provider therefore
needs a transaction or cross-writer claim covering lookup, creation and
publication; transferring a claim must prevent its preceding owner from
publishing afterward. Published material remains unchanged until explicitly
removed. Separate `GetAsync` and `SetAsync` calls do not provide this
guarantee, even when each call uses a transactional backend.

For a single-writer host, register an explicitly selected secret store:

```csharp
services.AddSecretStoreCertificateRequestIssuanceStore(
    secretStore, server.NamespaceUris, "gds-database");
```

`SecretStoreCertificateRequestIssuanceStore` borrows that store and uses
namespace URIs to retain identifiers across namespace-index changes. Its
serialization applies within one adapter instance only; exactly one instance
may own the database scope, including across processes. `ISecretStore` supplies
neither a cross-writer claim nor a restart-durability guarantee. The host must
select storage that persists a complete value before `SetAsync` returns, protect
its contents, and retain the same database scope across restarts.
`InMemorySecretStore` does not provide restart recovery. Multiple registrar
writers need a different receipt provider and coordinated request and lifecycle
transactions; the built-in adapter does not implement HA recovery.

A failure before receipt publication leaves the pending credential unchanged,
and issuance may repeat on retry. After complete publication, a retry can reuse
the receipt even if the store committed it but failed to return confirmation.
A read error or corrupt receipt stops completion without regenerating material.
The host owns receipt retention and calls `RemoveAsync` only when no completion
retry needs the receipt. Receipts contain private-key output for new-key
requests, but do not retain its password. They do not prove installation.
An accepted request still returns `BadInvalidArgument` before consulting its
receipt. Recovery of a response lost after server acceptance remains incomplete.
The client-side receipt described below can retain a response that reached the
client before a later trust download or installation failure.

## Activate issued credentials

DCA delivery retains the issued certificate separately from the active one.
Authorization compares the server's actual authenticated channel peer certificate
with the pending certificate; a request-supplied identifier or an authenticated
channel using the old active credential cannot confirm the replacement.
Only a matching peer certificate promotes that credential and retires the
preceding DCA certificate. Restart
preserves both states. Repeating delivery of the same certificate does not
change the transition; delivering a different certificate while one is pending
returns `BadRequestNotAllowed` instead of overwriting an installation in progress.
Persisting issuance does not by itself prove installation.

The GDS TrustList read path checks the current channel's device and managed
application relations against the stores assigned in the shared application
database, then rechecks the application policy. A known device cannot read an
unrelated group's TrustList through an administrator-role fallback. The
`TrustList.SetReadAuthorization` callback is awaited on Open, OpenWithMasks,
Read and Close; installing it disables those methods' synchronous dispatch.
Write access retains the existing GDS policy, so DCA read authorization cannot
modify a shared group's trust material. Both device-management workflows still
require host-configured connection and trust providers. Select
`FileSystemDeviceRegistrarLifecycle` for single-host registrar restart
persistence; `MemoryDeviceRegistrarLifecycle` retains state only within the
current process.
