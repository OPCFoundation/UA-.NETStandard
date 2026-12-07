<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Configure a device registrar

[Device onboarding guide](Onboarding.md) | [Pull onboarding](OnboardingPull.md) | [Push onboarding](OnboardingPush.md)

The registrar runtime binds `ProvideIdentities`, `UpdateSoftwareStatus`,
`RegisterDeviceEndpoint`, `GetManagers`, and `RegisterManagedApplication`
through `DeviceRegistrarState.BindToRuntime`. Configure it with
`.AddDeviceRegistrar(configureProviders)` on the server or GDS builder.
The host supplies its shared GDS application database, lifecycle storage,
application authorization, push scheduler, manager descriptions, audit
reporter, identity selector, candidate storage, and onboarding policy.
The builder rejects missing runtime providers and registers
`DeviceRegistrarNodeManagerFactory`. The GDS host loads the registrar namespace
through this factory, binds the runtime and ticket administration, attaches
the managed authority lists, and restricts registration-event permissions.
When both server kinds share a service collection, the GDS builder selects the
registrar namespace and certificate-issuance gate only for the GDS. The regular
server builder selects its namespace factory only for that server; it does not
enable onboarding certificate authorization on the cohosted GDS. This routing
does not create independent runtime or trust-provider instances for two
registrars in the same service collection.
The existing GDS directory retains ownership of its application model nodes.
Ticket hosting also requires the registered `ITicketStore`,
`IOnboardingTicketValidator`, and `ICertificateManager`; missing services reject
factory resolution. A direct host can construct the factory with those
dependencies. Do not register another node manager for the same onboarding
namespace.

Select `services.AddHostedFileSystemDeviceRegistrarLifecycle(checkpointPath)` before
registering the runtime to persist candidate identities, software approval,
application relations and pending DCA issuance through one provider. The model
factory binds this provider to its running server's namespace table before
publishing registrar methods; calls before binding return `BadServerHalted`
without reading or writing a checkpoint. Do not construct a separate table with
assumed namespace indexes. Direct hosts can still supply their actual table to
the `FileSystemDeviceRegistrarLifecycle` constructor. The path requires one
writer and protection against changes by other applications; this provider does
not coordinate multiple processes or replicated registrars.

For GDS issuance receipts, use
`gdsBuilder.AddSecretStoreCertificateRequestIssuanceStore(secretStore, scope)`
to bind the adapter to that GDS's actual namespace table during pre-startup.
The binding does not run on a regular server sharing the container. Receipt
access before binding returns `BadServerHalted` without invoking issuance or
accessing the secret store. The existing service-collection overload remains
available to direct hosts that already own the running server's namespace
table. Both paths require one writer per secret-store scope and retain the
host's responsibility for storage durability.

## Configure auditing and software approval

Select `services.AddHostedDeviceRegistrarAuditing()` before registering the
runtime to route audit calls through the standard factory's restricted native
event reporter. The adapter resolves without constructing server nodes; the
factory attaches it after model initialization and detaches it during shutdown.
Calls without an active model return `BadServerHalted`, and another live model
cannot replace its reporter. An existing custom `IDeviceRegistrarAuditReporter`
is retained. Direct hosts can continue constructing and injecting their own
`DeviceRegistrarAuditReporter`; the hosted adapter supports one registrar per
service collection.

Enable server auditing with
`options.ConfigureBuilder = server => server.SetAuditingEnabled(true)` when
configuring the GDS host. Registering the hosted reporter does not enable
auditing; when auditing is disabled, the reporter rejects delivery with
`BadInvalidState`. The registrar sample enables auditing before startup so its
ticket, identity and approval operations can report their required events.

`UpdateSoftwareStatus` requires the host's SoftwareUpdateAdmin role. Part 21
names this role, but the published onboarding model assigns no standard NodeId
to it. Select the actual host role with
`services.AddDeviceRegistrarSoftwareUpdateRole(roleId)` before resolving the
runtime; `roleId` must identify a local node by namespace URI. The host publishes
the role and grants it to the authorized software-update sessions. Direct
construction uses `DeviceRegistrarRuntime.SoftwareUpdateAdminRoleId`.
Without this selection, software status changes return `BadConfigurationError`;
RegistrarAdmin does not substitute for SoftwareUpdateAdmin.

## Choose a push scheduler

For an in-memory supervised push queue, register
`services.AddDeviceRegistrarPushScheduler<MyPushProcessor>(capacity: 32)` before
the registrar's provider check. `MyPushProcessor` implements
`IDeviceRegistrarPushProcessor`; it owns real channel authentication, certificate
operations, software approval and retained lifecycle recovery. The registration
shares one `DeviceRegistrarPushScheduler` between runtime acceptance and the
hosted worker. Direct hosts can construct that worker and call its asynchronous
start/stop methods.

The worker processes one attempt at a time and copies each accepted application
description. A full queue returns `BadTooManyOperations` without waiting; before
startup and after shutdown, acceptance returns `BadServerHalted`. Cancelling a
call after acceptance does not cancel its queued attempt. Without a work store,
host shutdown reports unprocessed registrations and acceptance does not survive
process termination. Processor failures are logged with a classified application
identity rather than retried in a loop.

For durable acceptance, register
`AddFileSystemDeviceRegistrarPushWorkStore(checkpointPath, fileSystem)` before
`AddDeviceRegistrarPush`. The worker persists each announcement before returning
from acceptance, records processing before contacting the device, and removes
the record only after processing completes. Restart restores pending work and
requires `IDeviceRegistrarPushRecoveryProcessor.ReconcileInterruptedAsync` before
repeating an interrupted attempt. Failed attempts remain retained for a later
restart; a failed reconciliation does not authorize another processing attempt.
The standard processor reads authenticated device state and retained
enrollment, issuance, trust, and lifecycle evidence before resuming.

One scheduler and store instance must exclusively own the checkpoint path.
The filesystem store stages and flushes complete binary checkpoints, then
publishes them through `IFileSystem.Replace`. Corrupt state, unsupported versions,
and capacity violations reject startup or acceptance instead of discarding work.
The selected filesystem must publish replacements indivisibly; this adapter
does not coordinate multiple processes or guarantee power-loss durability of an
operating-system cache. Distributed hosts need a transactional
`IDeviceRegistrarPushWorkStore`.

If a durable enqueue throws, the scheduler reads the store while it still
holds acceptance. It queues the item only if the store contains exactly one
record with the generated work identifier, the same application description,
and state `Pending`. The scheduler logs the write error as a warning when the
read confirms acceptance. If the read does not confirm acceptance, the
scheduler rethrows the write error. If the read also throws, the scheduler
reports both errors in an `AggregateException`.

The read does not use the caller's cancellation token because the write may
already have accepted the item. The scheduler does not retry the write or
generate a new work identifier during confirmation.

`Dispose` rejects new work without waiting for an enqueue already in progress.
The scheduler defers queue closure and worker cancellation until the enqueue
finishes, including inserting an item whose durable write succeeds or is
confirmed. Stop and wait for the worker before disposing its borrowed store
and processor. On restart, the scheduler recovers pending work and reconciles
interrupted work before processing it again.

For an existing GDS application, the runtime records the device relation before
refreshing shared application metadata. A conflicting relation therefore cannot
change another device's registration. The GDS database and lifecycle provider
commit separately: an association can remain if the later metadata update fails,
and a newly registered GDS entry can remain if recording its relation fails.
Retries use the same shared application identifier.

## Select and validate device identities

`OnboardingIdentitySelector` searches validated out-of-band tickets before
device-supplied tickets. It matches certificate subjectAltName URIs without
interpreting unrelated URI names, follows nested composite membership to the
outermost composite, and rejects product-only certificates for composite
members. Selection retains the matching device ticket and the containing
composite's signed envelope separately; a composite membership list cannot
replace the device ticket or supply additional identity trust anchors.
Its `IOnboardingIdentityTrustProvider` must validate the selected
certificate against the authorities in the matching ticket, including the
applicable revocation checks. Register the default provider and selector through
`.AddOnboardingIdentities(trustedIdentityStorePath, issuerIdentityStorePath)`.
The managed `DeviceIdentityAuthorities` list supplies issuer and CRL material;
only authorities from the accepted matching ticket establish trust for the
call. A missing revocation list rejects identities with CRL distribution point
or authority information access extensions. Without either extension, unknown
revocation status is permitted and the decision is logged.
Provision issuer certificates and applicable CRLs in the managed stores.
Ticket validation does not verify RFC 3161 signing timestamps; an expired
signing authority is rejected rather than accepted on an unverified timestamp.

## Bind push identity to the channel

For push admission, `OnboardingPushIdentityValidator` reads the device's
`RequestTickets` through a generation-bound encrypted session and passes only
the transport's actual server certificate to that same identity selector.
Additional certificates from the channel chain supply issuers, not alternative
device identities. A discovery certificate is not used as proof. Validation
rejects a selector that returns a different certificate and rejects a channel
generation change before returning. `AddDeviceRegistrar` registers the validator;
direct hosts can construct it with their selector and telemetry.

```csharp
await using OnboardingPushSession admitted = await pushIdentityValidator.CaptureAsync(
    deviceSession, provisionableDeviceId, cancellationToken);
OnboardingIdentitySelection identity = admitted.Identity;
ISession pushSession = admitted.Session;
```

Construct every subsequent generated certificate or TrustList client with
`admitted.Session`. Each dispatch checks the original authentication token,
namespace tables and physical channel, and requires encryption. It rejects a
replacement generation rather than following a reconnect. Disposing the admission
context releases only local client resources; the caller retains ownership of its
connection. `ValidateAsync` remains available for an identity check without a
retained context, but its result does not authorize requests through another
session.

`ServerPushConfigurationClient.CaptureAsync` reuses the existing certificate and
TrustList implementation on an already authorized encrypted session. Pass
`admitted.Session` to retain the device admission through those operations:

```csharp
await using ServerPushConfigurationClient push = await ServerPushConfigurationClient.CaptureAsync(
    registrarConfiguration, admitted.Session, ct: cancellationToken);
ByteString csr = await push.CreateSigningRequestAsync(
    certificateGroupId, certificateTypeId, subjectName,
    regeneratePrivateKey: false, nonce: default, ct: cancellationToken);
```

The borrowed client does not elevate or restore user credentials, reconnect, or
close the remote session. The server evaluates the identity that the host
authenticated before capture. Connection-management methods and endpoint
retargeting reject borrowed clients; `DisposeAsync` releases only the local
capture. `AddGdsClient` also registers
`Func<ISession, CancellationToken, ValueTask<ServerPushConfigurationClient>>` for
hosts that inject the capture factory. The caller disposes each returned client;
the existing singleton push client retains its connection-owning behavior.

The host still owns initial channel trust. This helper does
not approve an application, install credentials, satisfy a software-update gate,
or implement the supervised `IDeviceRegistrarPushScheduler`.

## Persist registrar lifecycle state

For a single-host registrar, `FileSystemDeviceRegistrarLifecycle` retains
identity candidates, active and pending DCA certificate bindings, software approval and
managed-application relations across restart. Register the same instance for
the lifecycle contracts:

```csharp
services.AddFileSystemDeviceRegistrarLifecycle(
    checkpointPath, server.NamespaceUris, fileSystem);
```

Select this provider before registering other lifecycle providers; conflicting
registrations are rejected. Without an explicit `fileSystem`, registration uses
the container's `IFileSystem`, or the local file system if none is registered.

The provider uses `IFileSystem`, stages a complete checkpoint, and calls its
indivisible `Replace` operation after writing and flushing the staged content.
A failed publication leaves the preceding checkpoint authoritative; a corrupt
checkpoint rejects reads and writes instead of becoming an empty database.
Namespace URIs preserve application identifiers when namespace indexes change
after restart. One provider instance must exclusively own the checkpoint path,
and the host must protect it against unauthorized writes. Multiple writer
processes and replicated registrars require a transactional lifecycle provider.
This checkpoint does not implement device-side recovery, reset or certificate
revocation.

## Report identity acceptance

`DeviceRegistrarAuditReporter` reports accepted identities with the exact
signed ticket envelopes and software status with its revision. It restricts
the onboarding event hierarchy, including installed subtypes, to `SecurityAdmin`
receivers. Reporting awaits `IServerInternal.ReportEventAsync`; the native
event dispatcher checks `ReceiveEvents` on the event type and source node for
each monitored session before queuing the complete event. Unauthorized sessions
receive no event, including when its fields contain signed tickets.
Disabled auditing or broadened event permissions reject reporting;
the error is returned to the caller. The lifecycle update may already be
committed when reporting fails; a retry retains the shared application identifier.
A custom identity selector using this reporter must retain the signed envelopes
in `OnboardingIdentitySelection`.
