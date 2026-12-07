<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Onboard a device with pull DCA

[Device onboarding guide](Onboarding.md) | [Registrar setup](OnboardingRegistrar.md) | [Device setup](OnboardingDevice.md)

`PullDcaWorkflow` borrows a container-owned `ManagedSession` and uses generated
registrar and certificate-directory proxies. Its identity and credential
providers retain private keys, select the returned device identity, and install
issued credentials through the existing certificate stores; the workflow does
not close or dispose that session. A required software update invokes the
configured software manager before certificate issuance.

`RunAsync` copies the offered certificate bytes, tickets and managed-application
records before borrowing a connection. Changes to the caller's input buffers or
application records during an operation do not change its identity offer or
application registrations.

For candidates retained by `IProvisionableDeviceRegistrarStore`, use
`PullDcaRegistrarSelection.SelectConfigured` with the operator-selected endpoint,
expected registrar application URI and resolved registrar/directory node identifiers.
It rejects missing or ambiguous matches before a connection is opened. Selection
does not validate the remote certificate or grant trust; the managed session must
still enforce the host's registrar certificate policy. The connected device sample
can initiate this pull operation when its endpoint and expected registrar
ApplicationUri are configured.

## Poll for certificate issuance

Certificate polling is bounded by `MaximumFinishAttempts`. When approval remains
pending, `PullDcaCertificatePendingException` retains the application and request
identifiers. Persist those identifiers with the original registrar, certificate
profile and retained private key. `CompleteCertificateRequestAsync` polls that
same request and installs its result without generating another key or starting
another request. It does not reconnect the DCA or finish the remaining device
lifecycle. Polling an already-consumed server request cannot recover a response
that was never retained locally without the signing-recovery path below.

Timeout, communication-loss and closed-connection/channel errors consume that
same finish-attempt budget and retry the original request after `FinishRetryDelay`.
The workflow does not regenerate the CSR, submit another signing request or
change the selected channel identity. The borrowed managed session owns transport
recovery. When the budget is exhausted, the final transport error propagates;
authorization and certificate-validation failures are not retried. Cancellation
also stops the retry delay. A retry that returns `BadInvalidArgument` still
requires the explicit request-bound signing-recovery provider below; transport
retry alone does not establish that a recovered assignment is fresh.

## Retain signing receipts

Register `IPullDcaCertificateReceiptStore` to retain received signing output
before the workflow downloads trust or invokes the credential installer.
`CompleteCertificateRequestAsync` then reuses that output without calling
`FinishRequest` again. The installer remains responsible for validating the
issued certificate against its retained key and for tolerating repeated
installation after partial effects. The receipt contains public certificates,
not the key, TrustList, or proof of installation.

For a single-owner client using an explicitly selected `ISecretStore`, configure
the receipt adapter on the GDS client builder:

```csharp
gdsBuilder.AddPullDcaCertificateReceipts(registrarNamespaceUris, "device-receipts")
    .AddPullDcaWorkflow();
```

After restoring the original key and channel identity, resume the saved request:

```csharp
PullDcaWorkflow workflow = provider.GetRequiredService<PullDcaWorkflow>();
PullDcaCredentials credentials = await workflow.CompleteCertificateRequestAsync(
    registrar, savedApplicationId, savedRequestId, savedCertificateProfile,
    cancellationToken: cancellationToken);
```

The namespace table must match the selected registrar session. The adapter binds
each receipt to the endpoint, registrar and directory nodes, application,
request, and certificate profile; namespace URIs preserve those bindings when
indices change after restart. A profile mismatch, read failure or corrupt
receipt stops recovery without repeating the network call. The adapter serializes
one instance only, so one instance must exclusively own its scope across all
processes. Its 16 MiB binary checkpoint limit supplements the standard codec
quotas. Storage must publish complete values before returning; restart durability
depends on the chosen store. A distributed provider must implement the
interface's exclusive receive-and-publish operation across writers.
The receipt adapter alone cannot recover an accepted response lost before
local publication.

## Recover interrupted requests

[Part 12 §7.9.5](https://reference.opcfoundation.org/specs/OPC-10000-12/v1.05.07/7.9.5)
defines recovery when a repeated `FinishRequest` returns `Bad_InvalidArgument`
after a network failure. A client that used `StartSigningRequest` can read the
currently assigned certificate through `GetCertificates`; a client that used
`StartNewKeyPairRequest` must start a new key-pair request. `PullDcaWorkflow`
supports both paths. Register an `IPullDcaSigningRecoveryProvider`
to enable its `GetCertificates` recovery path. Direct construction accepts the
same optional provider.

Select `PullDcaCertificateRequestMode.NewKeyPairRequest` through
`PullDcaRequest.DcaCertificateRequestMode` or each managed application's
`CertificateRequestMode`. The default remains `SigningRequest`.
Register an `IPullDcaNewKeyPairCredentialProvider` before selecting key-pair
requests; unsupported requests are rejected before connection admission.
The workflow requests PFX output over an encrypted SecureChannel and clears
its private-key buffer after use. The installer validates that the private
key matches the issued certificate and retains it in the selected certificate
or secret store. The public signing receipt store does not hold private keys.

For restart recovery, register the host's `IProtectedPullDcaRecoveryStore`
with `AddPullDcaKeyPairRecovery`. The workflow checkpoints the received PFX
before downloading trust or installing credentials. It can reuse a retained
result without repeating `FinishRequest` and removes the checkpoint only after
the installer verifies installation. See [Recover pull DCA key-pair
requests](GDS.md#recover-pull-dca-key-pair-requests) for the store contract and operator reset
procedure.

`MaximumNewKeyPairRestarts` bounds replacement requests after
`Bad_InvalidArgument`; the default permits one restart. Key-pair recovery never
uses `GetCertificates` as a replacement for a lost private key. With a saved
request ID, the workflow calls `FinishRequest` for that ID. If the registrar
already accepted `FinishRequest` but the Client lost the response before
retaining the private key, recovery requires a fresh key-pair request. If
Start may have succeeded but its request ID is unknown, the protected
checkpoint prevents automatic redispatch until the host reconciles the
attempt and resets the checkpoint.

For signing recovery, the workflow requests certificates for the original
application and group, requires exactly one assignment for the original
certificate type, downloads a complete TrustList, and invokes the provider
before retaining or installing output. The provider must match the
retained registrar/request binding, prove
the original private key, and validate the application URI, certificate validity
and trust. It must also reject stale assignments: an old certificate with a reused
public key is not proof that the original request completed. Missing evidence
must reject recovery. No provider is registered implicitly. The
`OnboardingClient` sample opts in when `--signingJournal` and
`--signingKeyStore` are both configured with `--pull true`; it registers its
device credential provider for recovery and request observation. The journal
retains the registrar, application, request, group, type, CSR and public key
certificate, while the separate signing store retains the private key. The
sample resumes a `Started` request after restart and validates a certificate
read through `GetCertificates` against that binding and the retained key.
Without the journal options, `Bad_InvalidArgument` remains visible; the
separate `--resume*` path does not recover an accepted response whose completion
reply was lost.
