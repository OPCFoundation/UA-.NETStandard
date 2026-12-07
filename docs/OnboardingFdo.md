<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# FDO onboarding for OPC UA GDS

[Device onboarding guide](Onboarding.md) | [External authentication handoff](OnboardingExternalAuthentication.md)

[Part 21 §7.4.2](https://reference.opcfoundation.org/specs/OPC-10000-21/v1.05.04/7.4.2)
describes an FDO Owner supplying the DCA credential through `fdo.csr`.
The opt-in `OPCFoundation.NetStandard.Opc.Ua.Gds.Fdo` package connects the
FDO Owner and Device enrollment callbacks to OPC UA onboarding on .NET 10 and
.NET 11. While it depends on prerelease `Fdo`, the adapter stays on the preview
channel even when base GDS ships a stable release.
The base GDS packages, including their .NET Framework 4.8 targets, do not depend
on FDO.

## Configure the Owner

On the Owner, use `FdoRegistrarEnrollmentPolicy` as both the FDO enrollment
handler and the GDS external-authentication policy. Configure the approved
wire-order Device GUID and attestation certificate SHA-256 pin, the DCA
application and product URIs, and the GDS signing group. Register the same
policy instance with both paths. The ordinary external authentication provider
still verifies the configured CA trust; the application policy still approves
software requirements and the identity.

Supply `IFdoEnrollmentReceiptStore` for each product and application pair.
Every writer for that pair must share an atomic storage scope. The Owner
persists the pending receipt before returning the certificate, then commits
that exact issuance after authenticated `Done20`. Commit does not prove that
the Device received `DoneAck20`. An interrupted run must be reconciled before
new issuance; the module neither overwrites an existing receipt nor assumes
an unsuccessful callback left storage unchanged.

For tests and single-process demonstrations, explicitly register
`InMemoryFdoEnrollmentReceiptStore` instead. It enforces exclusive creation
and atomic replacement, but loses receipts on restart. Do not use it to
authorize production devices or as a fallback when durable storage fails.

## Configure the Device

On the Device, construct `FdoDeviceEnrollmentHandler` per session with the
expected Device GUID and exact CSR. Supply a validation callback that checks
the issued leaf against enrollment trust and the locally retained key without
installing it, and an installation callback that durably persists the key
pair before activation. The adapter only hands the validated leaf to the
installation callback after the FDO Device authenticates `DoneAck20`. The host
must reconcile uncertain installation before starting a new session.

The adapters support initial client-key enrollment only. The
[loopback sample](../samples/Gds/FdoOnboarding/README.md) shows a local
deployment with demo PKI, in-memory receipts for FDO 2.0 credential reuse and
single-writer durable storage for FDO 2.0 replacement and FDO 1.1 enrollment.
Do not use the sample's storage or approval defaults as a distributed
deployment policy.
The sample does not establish interoperability with another FDO implementation.
For device-only enrollment against running FDO roles, see the
[OnboardingClient FDO mode](../samples/Gds/README.md#enroll-a-provisioned-fdo-device).

## Select the FDO protocol

`Fdo` `0.2.1-preview` is the NuGet dependency version. For the protocol,
`OnboardingClient` accepts `--fdoVersion 1.1` or `--fdoVersion 2.0`.

| FDO protocol | When to select it | ServiceInfo |
| --- | --- | --- |
| 1.1 (wire version 101) | The Device already has a complete FDO 1.1 credential and voucher, and all FDO roles are configured for 1.1. | `opcua.dca` |
| 2.0 (wire version 200) | The Device and its FDO roles use 2.0. This is the default when no version is specified. | `fdo.csr` |

Select the version that matches provisioning. If an FDO role rejects the request,
do not retry with a different protocol version. Keep 1.1 and 2.0 Rendezvous
records separate.

For version 101, pair `Fdo11DeviceEnrollment` with `Fdo11OwnerEnrollment`
over HTTP(S). Both peers must support the `opcua.dca` ServiceInfo module.
It is a paired extension that uses the certificate handoff described in
[OPC 10000-21 §7.4.2](https://reference.opcfoundation.org/specs/OPC-10000-21/7.4.2),
not the `fdo.csr` module named by that clause. It supports initial
certificate-backed enrollment with credential reuse and accepts a DER CSR
and leaf of at most 1200 bytes each. The Owner takes the Device GUID and
attestation leaf from the same voucher the FDO role authenticates, not
from ServiceInfo. The Device validates the issued leaf against its retained
key and enrollment CA before confirming it. The Owner commits the exact
receipt after authenticating `Done`, before returning `Done2` to the HTTP
host. The Device installs the leaf only after authenticating `Done2`.

For an already provisioned Device, use `Fdo11InstalledDeviceEnrollment` with a
host implementation of `IFdo11InitialProvisioningProvider`. The provider opens
the authorized, still-installed initial record by ID and reopens its ECDSA
attestation and opaque HMAC handles. Hold the record and key binding through the
lease until enrollment finishes. Supply the original CBOR voucher-header tag and
leaf-first certificate array, plus the independently provisioned wire-order
Device GUID and encoded Manufacturer key digest. A GUID, key digest and secret
alone cannot reconstruct a version-101 credential. See the [Fdo import
contract](https://github.com/marcschier/fdo/blob/v0.2.1-preview/docs/Fdo11InitialCredentialImport.md).

Import runs before TO1. It uses the installed FDO credential as-is, without
rerunning Device Initialize. The host and an installed Device-applicable
directive must both allow the Rendezvous endpoint. The host separately admits
an Owner address matching a TO1 candidate; the Device authenticates the redirect signature
against the voucher-proven Owner during TO2, before it sends its proof or
CSR. Keep the original HTTPS name for TLS and pin the connection to the
admitted IP. This path does not use direct bypass and does not support
credential replacement, EPID, or peers without `opcua.dca`.

## Configure a single-host deployment

Use a private `FileFdoEnrollmentReceiptStore` directory for each Owner
enrollment scope and a different private directory for the Device journal.
Inject the Owner store into `FdoRegistrarEnrollmentPolicy`; wrap Device
enrollment with `FdoDeviceEnrollmentJournal.BeginAsync` before starting TO2.
The host must keep the original CSR and its private key in its configured
credential store. The journal stores fingerprints, not private keys or
voucher secrets.

The file store acquires an exclusive writer lease and publishes records by
flushing a staging file before an atomic move in the same directory. It is
a process-restart reference for a local filesystem, not a guarantee against
media failure or rollback. Don't use it on a shared filesystem. A distributed
provider must make creation and expected-value replacement atomic across
writers, fence expired owners, and return success only after durable publication.

To qualify the deployment, run the Owner and Rendezvous separately from the
Device, with HTTPS and provisioned credentials. Verify that the exact leaf
persisted with the retained key opens a fresh encrypted OPC UA connection
and that `GetManagers` succeeds. Repeat with a withheld `Done2` (1.1) or
`DoneAck20` (2.0) and a
restart between credential persistence and activation. Verify that neither
case causes a new issuance automatically. The local demo does not qualify
this deployment or establish independent FDO interoperability.

For provisioned credentials, resolve the attestation and DCA keys through the
host's certificate management. Assign a protected, versioned voucher secret
reference to `FdoDeviceSessionOptions.VoucherHmacSecretHandle`:

```csharp
var voucherHandle = new SecretStoreFdoVoucherHandle(
    protectedSecretRegistry, provisionedSecretId, FdoDeviceHmacAlgorithm.HmacSha256);
using var deviceStore = new FileFdoEnrollmentReceiptStore(deviceJournalDirectory);
var journal = new FdoDeviceEnrollmentJournal(deviceStore);
FdoDeviceEnrollmentHandler enrollment = await journal.BeginAsync(
    deviceGuid, originalCsr, validateLeafAgainstRetainedKey, persistAndActivate, ct);
// Set VoucherHmacSecretHandle to voucherHandle and EnrollmentHandler to enrollment.
// Do not also set VoucherHmacSecret.
```

Register a protected backend with the host's `ISecretRegistry`; the handle
doesn't register a default store or return secret bytes to the FDO role. Use
a host-provided hardware handle instead when the secret must never be
materialized in process memory. Load the attestation key from the configured
store without exporting it to the enrollment journal. Configure FDO HTTPS
trust, Owner-side Device attestation trust, Device-side DCA enrollment CA
trust, and OPC UA peer trust independently. Use CA anchors and current
revocation data for enrollment trust; installing a DCA certificate must not
change the registrar peer trust.

## Reconcile an interrupted enrollment

The Owner records intent before asking GDS to sign. A retained intent without
an issued receipt means the signing outcome is uncertain; a subsequent
startup must not issue again. A committed Owner receipt proves acceptance of
`Done20`, not delivery of `DoneAck20`. On the Device, a validated fingerprint
alone doesn't permit installation. Entering the installation callback records
that the FDO role delivered its authenticated completion callback; installation
is recorded as complete only after the host callback returns successfully.

Neither adapter automatically replays FDO or clears a retained attempt. Stop
both enrollment writers before reconciliation. Compare the Owner's retained
evidence with issuer records and the Device's retained key and installed
certificate. `MatchesCompletedInstallationAsync` checks the completed Device
journal against the original CSR and installed leaf. The host still needs to
verify that the matching private key is available. If completion cannot be
established, revoke or invalidate the
uncertain issuance before clearing the enrollment scope and starting a fresh
run. Do not copy an old receipt into a new scope to assert completion.

## Withdraw an admitted device

Changing the configured pin or the enrollment receipt does not withdraw a
device already registered by the DeviceRegistrar. Stop new FDO issuance for
the identity, then revoke the credential at the issuing CA and publish the
updated revocation data to the registrar's channel trust. Removing a peer
pin alone is insufficient if the registrar still trusts its issuing CA.
Terminate already authenticated sessions as part of the deployment's
withdrawal procedure; don't assume a trust store update closes them. A
custom lifecycle provider must also remove the affected identity candidate,
device authorization, and application associations as required by its
policy before reusing the identity. Setting software status to unapproved
restricts issuance but does not withdraw registrar access.
