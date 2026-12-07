<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Register and validate onboarding tickets

[Device onboarding guide](Onboarding.md)

`Opc.Ua.Gds` ships the generated `Opc.Ua.Onboarding` model,
including the well-known `DeviceRegistrar` instance and the typed
`DeviceRegistrarAdminTypeClient`. `OnboardingClient` is the DI-friendly
facade for loading and removing encoded tickets:

```csharp
NodeId registrarId = ExpandedNodeId.ToNodeId(
    Opc.Ua.Onboarding.ObjectIds.DeviceRegistrar_Administration,
    session.NamespaceUris);

var onboarding = new OnboardingClient(session, registrarId, telemetry);
ArrayOf<StatusCode> results = await onboarding.RegisterTicketsAsync(
[
    firstTicketJson,
    secondTicketJson
]);
```

The public contract follows Part 21: tickets are
`ArrayOf<string>` (`EncodedTicket` is a String subtype), and
the per-ticket results are `ArrayOf<StatusCode>`.
Each string contains the signed JSON envelope, not Base64-encoded JSON.
This representation is specified in
[Part 21 v1.05.04 §8.2.1](https://reference.opcfoundation.org/specs/OPC-10000-21/v1.05.04/8.2.1)
and in the matching
[namespace-zero NodeSet](https://github.com/OPCFoundation/UA-Nodeset/blob/UA-1.05.04-2025-01-08/Schema/Opc.Ua.NodeSet2.xml)
(`i=25726`, subtype of `i=12`).

On the server, load the generated model and bind the standard
administration object to an injected ticket store:

```csharp
NodeStateCollection nodes = new NodeStateCollection()
    .AddOpcUaGds(context)
    .AddOpcUaOnboarding(context);
DeviceRegistrarState registrar =
    nodes.OfType<DeviceRegistrarState>().Single();

registrar.Administration!.BindToTicketStore(ticketStore, ticketValidator);
```

## Register ticket services

Register ticket services with
`.AddOnboardingTickets(trustedTicketStorePath, issuerStorePath)` on the
server or GDS builder, using an injected `ICertificateManager`.
The GDS builder registers authority initialization on the GDS itself, including
when a regular server shares the service collection. The regular server builder
registers it on that server. Both use the explicitly injected certificate manager;
these registrations do not create separate per-server trust providers.
Repeated registrations may select the same authority-store paths. Selecting
different paths for the same authority kind in one service collection throws
before changing registrations; it does not silently retain the first paths.
Use separate service collections for registrars with independent default trust
contexts.
Resolve `IOnboardingTicketValidator` and pass it to the binding.
The validator accepts RFC 7515 general JSON serialization with protected
`alg`, `x5c`, and `cty` headers; a composite builder's signature also
identifies its composite through `opc-uri`. It decodes the UA payload
only after a SHA-2 signature and its signing authority have been verified.
For device-supplied tickets, the signer itself must be explicitly trusted;
trusting its root CA is sufficient only for tickets supplied out of band.

The handlers pass request cancellation to the validator and `ITicketStore`,
retain validated ticket metadata, and return a status for each input.
An invalid ticket returns `BadTicketInvalid` without entering the store.
The obsolete binding overload without a validator returns
`BadConfigurationError` for registration; it does not accept unverified
tickets. Removing a stored ticket does not revoke a device that was
already accepted.

## Persist tickets

Select filesystem persistence before registering the runtime:

```csharp
services.AddFileSystemOnboardingTicketStore(ticketCheckpointPath, fileSystem);
```

`FileSystemTicketStore` implements the same `ITicketStore` contract as
`MemoryTicketStore` and also supports direct construction. It retains the
exact envelope bytes, validated metadata and creation timestamp across
restart. Replacing a ticket ID replaces its record; removing it persists
that removal. Reads and enumeration return detached snapshots.

One provider instance must exclusively own its path. It serializes
read/modify/publication operations locally, flushes a staging file, then
uses the injected `IFileSystem.Replace` to publish the complete checkpoint.
The filesystem provider must make replacement indivisible. A failed
publication leaves the preceding checkpoint intact; publication and
staging-cleanup failures are both reported. Cancellation after replacement
does not report a committed update as uncommitted. The adapter limits the
complete file to 16 MiB and 10,000 tickets, rejects corrupt or incompatible
state on reads and writes, and never reconstructs an empty store from a
damaged file.

Protect the checkpoint against unauthorized writes. Persistence does not
validate envelopes, grant ticket authority or replace the registrar's
current trust checks. The fluent registration rejects a competing ticket
store without changing the existing registrations. Shared writers and
high-availability deployments need a provider with storage-level
coordination rather than multiple instances of this adapter.

Bind `TicketAuthorities` and `DeviceIdentityAuthorities` to their managed
certificate stores through `DeviceRegistrarAuthorityTrustLists`:

```csharp
var authorityLists = new DeviceRegistrarAuthorityTrustLists(
    registrar.Administration!, context, certificateManager, server, telemetry);
```

The node manager retains this binding and disposes it after active requests
have drained. Both authority lists need registered trusted and issuer store
paths. The file services use the manager's store resolver and notify the
manager after trust material changes, so validation does not retain an old
cached trust decision. A custom manager must implement `ICertificateStoreResolver`;
the binding does not substitute a process-global resolver. Reads and writes
require an encrypted authenticated SecureChannel and the `RegistrarAdmin` role;
the file-service limit is 1 MiB.
The fluent ticket and identity registrations initialize their authority
providers before node managers load, including when those providers have not
otherwise been resolved from the container.

## Create and sign tickets

Create a signed ticket with a private key resolved from the certificate store:

```csharp
var writer = new OnboardingTicketWriter(
    certificateManager.CertificateProvider, messageContext);
string ticketJson = await writer.WriteAsync(
    deviceTicket, signingCertificateId, issuerCertificates);
```

Supply-chain actors append their signature through `AppendSignatureAsync`.
Its required callback validates an existing trusted signature before the writer
accesses the new signing key. Select the validation source according to how
the actor acquired the ticket:

```csharp
string countersigned = await writer.AppendSignatureAsync(
    ticketJson,
    compositeSigningCertificateId,
    async (encoded, ct) =>
        (await ticketValidator.ValidateAsync(
            encoded, OnboardingTicketSource.OutOfBand, ct)).Ticket,
    compositeInstanceUri: compositeInstanceUri,
    ct: cancellationToken);
```

The writer preserves the encoded payload and every earlier signature, including
unprotected vendor metadata, and adds `opc-uri` to the new protected header.
Retaining timestamp metadata does not verify its RFC 3161 timestamp.
The writer and default reader share limits of 64 signatures, 16 certificates
per signing chain, and 1,048,576 characters per encoded ticket. Appending a
signature that would exceed either envelope limit returns `BadTicketInvalid`.

The obsolete `OnboardingClient` byte-input overloads decode UTF-8 before
dispatching String inputs. Invalid UTF-8 is rejected locally; the wire
representation is never changed back to ByteString.
See the runnable
[`samples/Gds` onboarding demo](../samples/Gds/README.md) for a secure
registrar/client round trip.
