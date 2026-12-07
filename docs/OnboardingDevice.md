<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Host a provisionable device

[Device onboarding guide](Onboarding.md) | [Pull onboarding](OnboardingPull.md) | [Push onboarding](OnboardingPush.md)

`ProvisionableDeviceRuntime` supplies the device-side ticket and registrar
configuration methods without creating a Resources hierarchy. `RequestTickets`
reads only explicitly configured ticket identifiers, decodes UTF-8 without
replacement characters, and validates each signed envelope through the injected
ticket validator. This local check does not replace the remote registrar's
device-supplied ticket policy. `SetRegistrarEndpoints` requires `SecurityAdmin`
on an encrypted authenticated channel and publishes detached candidate
descriptions through `IProvisionableDeviceRegistrarStore`. Storing a discovery
candidate does not trust its certificate.

## Persist registrar state

For a single-host device, select `FileSystemProvisionableDeviceRegistrarStore`
before registering the runtime:

```csharp
services.AddFileSystemProvisionableDeviceRegistrarStore(candidateCheckpointPath, fileSystem);
services.AddProvisionableDeviceRuntime(isSingleton, ticketIds);
```

`IProvisionableDeviceRegistrarStore.ReadAsync` returns the persisted candidates
as detached descriptions for the host's discovery process. The filesystem
adapter uses the standard UA binary codec, stages and flushes a complete
checkpoint, then publishes it through `IFileSystem.Replace`. Checkpoints are
limited to 16 MiB and the codec's standard field quotas. Unknown versions,
invalid descriptions, trailing content and unreadable files stop reads and
replacements; the provider does not erase damaged configuration. Clearing the
candidate list is an explicit empty replacement. One instance must exclusively
own the protected checkpoint path; this adapter does not coordinate writers
across processes or guarantee survival of an unflushed operating-system cache
after power loss. It stores no registrar approval, credential installation
checkpoint or software state, and does not implement device reset.

## Register the runtime and node manager

Register these services with
`.AddProvisionableDeviceRuntime(isSingleton, ticketIds)` after registering the
ticket and persistent registrar-store providers. The owning node manager binds
an existing `ProvisionableDeviceState` through `BindToRuntime`; singleton binding rejects separate
`ApplicationConfiguration` components. Runtime registration alone does not expose
a device resource. `ProvisionableDeviceNodeManagerFactory` publishes the
standard namespace-zero device identifiers through lifecycle override routing,
while the Part 22 manager retains ownership of `Resources`, `Communication`,
and its network model. Reference snapshots retain the published routing view
across browse continuations and manager removal or recreation. Connected
composition fixtures cover both factory registration orders; their presence
does not establish a passing execution result.

`ProvisionableDeviceSecurity` supplies device-side installation and reset
orchestration with an explicit `IProvisionableDeviceSecurityInstaller`. Its
`RequireRegistrarAsync` gate retains the first SecurityAdmin registrar's actual
channel certificate in a `Configuring` checkpoint before permitting a protected
configuration operation. A failed checkpoint write rejects the operation.
Restart preserves that owner without invoking credential installation, and
security reset releases the claim. Security checkpoints support versions 1
through 3; the configuration-owner state requires version 2 or later.

## Install pull credentials

For device-initiated installation, `InstallFromPullAsync` borrows an encrypted
stack session and checks the transport's actual registrar certificate against
the expected application URI and the device's current peer trust. It does not
accept discovery certificates or invoke an untrusted-certificate acceptance
callback. The local host selects the registrar from its persisted candidates
before connecting, for example with `PullDcaRegistrarSelection.SelectConfigured`.
Use `RequireConfiguredEndpoint` when the remote model NodeIds are not yet
available; resolve those identifiers from the authenticated session after
connecting.
The method uses the same installation checkpoint and platform installer as
inbound provisioning; the host does not fabricate an inbound administrator
context or replace certificate stores independently.

A pull credential provider can forward the downloaded public credentials to the
shared device-security owner. The existing private key must remain in the
device installer's configured application store:

```csharp
await deviceSecurity.InstallFromPullAsync(
    registrarSession,
    configuredRegistrarApplicationUri,
    new ProvisionableDeviceCredentials(
        downloaded.Certificate,
        downloaded.IssuerCertificates,
        downloaded.TrustList),
    cancellationToken);
```

## Recover pending installation

This API does not start outbound connections or retain unfinished certificate
requests. The connected `OnboardingDevice` sample can initiate one explicitly
selected pull operation after recovery and listener activation. Its credential
adapter reuses local identity selection and CSR generation but sends received
material through `InstallFromPullAsync`, not through a second store writer.
The sample requires a previously persisted registrar candidate and separately
configured peer trust. Its pull journal retains dispatch, request, receipt,
installation, and installed-DCA continuation state. A separate certificate store
retains attempt-bound signing keys without placing private keys in the public
journal. Startup resumes a retained signing request or received credential,
then verifies installed security before continuing `GetManagers` and
managed-application provisioning on a session authenticated with the installed
DCA certificate. An uncertain dispatch is not treated as an unused request and
cannot silently switch to another registrar. The sample does not execute a
software update required by the registrar.

Hosts using this recovery path register
`IProvisionableDevicePullInstallationJournal` before device security.
The fluent security registration injects that journal and exposes the same
state owner as `IProvisionableDevicePullInstallation` and
`IProvisionableDevicePullInstallationRecovery`. Installation compares the
attempt, registrar certificate, and received credentials before applying effects;
recovery verifies the installed private key before recording completion.
Reset records its intent in both security and pull state, revokes old
deployment operations, and retires retained attempt keys after completion.

Use `RequireInstalledRegistrarAsync` when access requires an already configured
DCA. It checks the installed state and registrar trust together, without
claiming an unconfigured device. Reading `GetStageAsync` and then calling
`RequireRegistrarAsync` is not equivalent: a reset between those calls could
cause bootstrap authorization to record a new configuration owner. The installed
check authorizes the current state; it does not reserve that state for a later
application mutation.

`CreateApplicationOperations` supplies the deployment lifetime used by independent
application configuration engines. The provider admits an operation only while
DCA credentials are installed and no uncertain security publication requires
recovery. Device installation, recovery and reset wait for admitted application
operations to finish. Once reset intent is persistent, existing providers reject
further operations, including deferred activation after a successful
`ApplyChanges` response; installing credentials again does not restore the old
providers. Recreate the application bindings for the new deployment. This
provider orders operations within one host; it neither authorizes a registrar
nor persists deferred effects across process termination.

## Store installation state

The installation checkpoint retains complete credentials and the actual
registrar channel certificate before invoking the installer. If installation
fails, only
that peer can retry the same credentials; another peer or different material
cannot replace the pending operation. After installation, registrar access is
validated against the installed TrustList through an isolated certificate
validation scope. The first registrar's leaf certificate is not a permanent
restriction: another registrar accepted by installed trust may manage the
configured device, as specified by
[Part 21 §7.3](https://reference.opcfoundation.org/specs/OPC-10000-21/v1.05.04/7.3).

`ProvisionableDeviceSecurityInstaller` retains the initial certificate and
private key in a separate identity store before configuration listeners open.
Unconfigured startup and the first direct configuration operation call
`IProvisionableDeviceSecurityDefaults.PreserveDefaultsAsync` before recording a
registrar or installation. Later recovery calls `VerifyDefaultsAsync`, which reads
the retained identity key and original TrustList without creating either. Missing
or corrupt defaults stop recovery; current operational trust cannot become the
factory reset configuration. Direct hosts call `PreserveDefaultsAsync` before
exposing configuration methods.
It captures the original TrustList once in the selected secret
store and binds that checkpoint to the application, stores and certificate
group. A reset reloads the retained identity key and restores that TrustList; it
does not call a software installer or remove installed software.

The installer claims only a pending key matching the issued certificate, or
reuses the matching active or retained identity key. Failed installation restores
a claimed key without replacing a newer request; both installation and
restoration errors are reported. After updating the certificate manager it calls
`IServerApplicationCertificateActivator`, whose standard-server implementation
updates endpoint descriptions and transport listeners and propagates activation
errors. The old application certificate is removed only after activation
completes. This is a local activation acknowledgement, not evidence that a
remote client has connected with the new certificate.

## Configure software approval and security

When a deployment requires software updates, register an
`IProvisionableDeviceSoftwareUpdatePolicy` with
`.AddProvisionableDeviceSoftwareUpdatePolicy(provider => deviceSoftwarePolicy)`,
or pass it to the installer's constructor. The policy reads the existing
software manager's durable state for the DCA application URI and throws if an
update or its approval is incomplete. Direct installation checks the policy
before changing stores or activating endpoints. Standard push completion and
startup recovery also check it before accepting a non-factory certificate.
Factory identity capture, default preservation and security reset remain
available without software approval; these operations do not change software
state. Omitting the provider means that the deployment requires no software
update, not that an update has been performed. This adapter does not provide a
software-update engine or replace the registrar's `UpdateSoftwareStatus` flow.

Select the application slot, identity store and existing pending-key provider:

```csharp
serverBuilder.AddProvisionableDeviceSecurity(
    "device-security", dcaApplicationUri,
    new ProvisionableDeviceSecurityInstallerOptions
    {
        ApplicationCertificate = configuredApplicationSlot,
        DeviceIdentityStorePath = deviceIdentityStorePath,
        DeviceIdentityStoreType = CertificateStoreType.Directory,
        CertificateGroupId = ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup
    });
```

The secret store must persist complete values across restart, and the identity
store must retain private keys independently of application-certificate rotation.
The host supplies passwords when those stores require them. A custom platform
can instead register its own installer:

```csharp
services.AddSingleton<IProvisionableDeviceSecurityInstaller>(deviceSecurityInstaller);
services.AddProvisionableDeviceSecurity("device-security", dcaApplicationUri);
ProvisionableDeviceSecurity security = provider.GetRequiredService<ProvisionableDeviceSecurity>();
await security.RecoverAsync(cancellationToken);
```

Register `ISecretStore`, `ICertificateManager` and telemetry before this
registration. The fluent registration adds an `IServerPreStartupTask` that calls
`RecoverAsync` before the standard server creates node managers or opens
listeners. Recovery errors abort startup. A directly constructed host must call
`RecoverAsync` before exposing operational endpoints.
`ProvisionableDeviceRuntime` resolves the optional `IProvisionableDeviceSecurity`
provider and gates `SetRegistrarEndpoints` through it. The built-in security
provider lets an authenticated `SecurityAdmin` replace candidates while the
device is unconfigured without recording the caller as the registrar. It
serializes the replacement with security transitions, rejects it while
configuration, installation, or reset is pending, and rejects it when security
recovery has not completed. After installation, the engineering client's
accepted encrypted session and `SecurityAdmin` role authorize candidate
publication; its certificate need not belong to the DCA's registrar TrustList.
The DCA's outbound registrar connections still require that TrustList, and
candidate metadata does not grant trust. A custom provider can implement
`IProvisionableDeviceRegistrarConfiguration` to coordinate replacements with
its own security state. Otherwise, the runtime calls its existing
`RequireRegistrarAsync` authorization method before storing candidates.
`AddProvisionableDeviceSecurity` also registers that same state owner as
`IPushConfigurationAuthorization`. Standard server hosting installs it on
`ServerConfigurationOptions.PushAuthorization` before creating the configuration
address space. `CreateSigningRequest`, `UpdateCertificate`, self-signed
certificate creation, certificate deletion, `ApplyChanges`, `CancelChanges` and
security reset await this policy after their existing channel and SecurityAdmin
checks. TrustList write-open, chunk writes, `CloseAndUpdate`, certificate
addition and removal use the same policy; a later denial does not consume an
existing write handle. Closing a handle without applying it remains available.

## Apply push credentials

Direct hosts set `ServerConfigurationOptions.PushAuthorization` to the state
owner and pass the options as `PushConfigurationDependencies.Options` when
constructing their `ServerNodeManager` (or `MainNodeManagerFactory`), which
hosts the server's `ServerConfigurationService`. A custom policy can
implement `IPushConfigurationAuthorization` without referencing the onboarding
library. `TrustList.SetWriteAuthorization` supplies the corresponding awaited
write policy for custom TrustList hosts; it replaces the constructor's write
callback, so that policy must also enforce its required channel and role checks.
The setter removes synchronous mutation callbacks rather than blocking on an
asynchronous decision. Existing hosts with no policy retain their original
access checks. SecurityAdmin on an
encrypted authenticated session is required for `InstallAsync`. The state
adapter has one exclusive scope owner and the same complete-publication and
durability prerequisites as the client receipt adapter. It does not provide
distributed coordination.

Standard push records installed device security inside the existing
certificate and TrustList transaction. `ProvisionableDeviceSecurity` implements
`IPushConfigurationCompletion`; the default coordinator appends this completion
after taking the staged operation batch, so another request cannot insert a
mutation after the security checkpoint. Completion reads the selected DCA slot,
including possession of its private key, and the complete current trust stores
through `IProvisionableDeviceAppliedSecurity`. A trust-only update leaves the
device in `Configuring` while the retained device identity remains active.
A changed DCA credential is validated against that trust and recorded as
`Installed`, without repeating installation or endpoint activation.

If completion fails, the coordinator compensates the preceding store changes
and does not schedule endpoint rotation. An uncertain checkpoint publication
blocks further registrar access until recovery. Startup compares an applied
checkpoint with the actual keyed certificate and trust stores; a mismatch aborts
startup rather than installing credentials over a compensated transaction.
If the process stopped after committing stores but before recording completion,
startup can reconcile those stores with the retained configuring registrar.
Trust-store enumeration order does not change the result. Checkpoint versions
1 and 2 remain readable; version 3 distinguishes applied stores from an
installation that still requires platform effects.

Custom installers need `IProvisionableDeviceAppliedSecurity` for this standard
push path. Custom transaction coordinators need
`IPushConfigurationTransactionCompletion`; an unsupported coordinator rejects
apply before committing anything. Direct installation still uses
`IProvisionableDeviceSecurityInstaller`. The original identity and trust
snapshot remain available for security reset.

## Reset the device

The same security instance is registered as `IServerConfigurationResetProvider`,
so the existing configuration node manager retains ownership of network
authorization, audit reporting and deferred shutdown. An application-controlled
physical reset can invoke its local `ResetToServerDefaultsAsync` entry point.
Reset intent is persisted before the platform callback runs; a failed reset
keeps registrar access disabled, and startup recovery retries it before accepting
a new registrar. The installer must restore device identity and security defaults
without deleting installed software. Corrupt checkpoints are reported without
being erased. The connected `OnboardingDevice` sample selects the concrete
installer and retained factory identity, with public-only security checkpoints,
standard network reset and an explicit local reset option. Its factory adds a
Part 22 `Resources` parent reference to the singleton device through the shared
lifecycle routing view alongside the Base Network manager. Connected recovery/reset fixtures are present; their
execution status is tracked separately, and source composition alone does not
establish successful endpoint switching, restart or reset over real
connections. See the
[device host procedure](../samples/Gds/README.md#host-the-connected-device).

## Replace a provisionable device's node manager

A host can replace the address-space manager for a running
`ProvisionableDevice` without replacing its runtime or its managed
applications. Use `ProvisionableDeviceNodeManagerFactory.QueueReplacement` from
host control-plane code with the exact current `NodeManagerSlotSnapshot`,
captured with `NodeManagerSlot.TryGetCurrent`.
This applies to a single replacement on the standard server. Generic
`PrepareAsync` and `ApplyAsync` are not the handoff entry points.

Use the same factory retained at registration or resolved from dependency
injection. The worker retains the exact device runtime, application provider,
security and update policies, and the original managed target bindings,
including their effective key stores and file providers. Replacement is not a
way to reload those providers or change the list of applications. The stock
Part 22 `Resources` manager continues to own the parent node.

`Good` means the worker accepted the request, not that publication succeeded.
Use lifecycle inspection and host telemetry to confirm the outcome. Never
wait for publication inside a device callback. Once the worker pauses the
predecessor, new device operations receive retryable `BadWouldBlock` while
admitted calls and their effects finish. If an open file or TrustList handle,
an active transaction, or pending file work cannot transfer, the worker
rejects the replacement instead of cancelling or migrating that work.

The successor uses the same target engine and reservation with new nodes and
handlers; initialization and recovery do not run again. Only the generation
in the published route can admit new effects. A failure before publication
starts can reopen the still-selected predecessor unless shutdown has begun.
A failure after irreversible publication starts but before the route changes
leaves the device closed and the lifecycle writer faulted; restart the host
rather than retrying the operation. If the route has already changed, a
cleanup failure does not reinstate the predecessor.
