<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# External authentication certificate handoff

[Device onboarding guide](Onboarding.md) | [FDO onboarding](OnboardingFdo.md)

The registrar accepts a DCA certificate installed by an external authentication
service under
[Part 21 §7.4.1](https://reference.opcfoundation.org/specs/OPC-10000-21/v1.05.04/7.4.1).
The service owns device authentication and key/certificate installation, and
must arrange credential trust with the deployment's Registrar,
SoftwareUpdateManager and CertificateManager. The
registrar validates the authenticated channel certificate against dedicated
authentication-service CA trust, then applies the host's approval policy for
the product instance and DCA application. Trusting an issuer alone does not
approve every device issued by that authority.

On an existing GDS builder, register an
`IDeviceRegistrarExternalAuthenticationPolicy` implementation that selects the
configured `ProductInstanceUri`, DCA `ApplicationRecordDataType` and software
requirements:

```csharp
gds.AddDeviceRegistrarExternalAuthentication(
    trustedStorePath: externalTrustedCaPath,
    issuerStorePath: externalIssuerPath,
    policyFactory: services => services.GetRequiredService<MyDeviceApprovalPolicy>());
```

`ExternalAuthenticationProvider` uses the shared `ICertificateManager` and its
separate `ExternalAuthenticationAuthorities` trust list. Populate that list
with authentication-service CA anchors, issuer certificates and current CRLs.
Leaf pins cannot replace CA anchors in this list. Normal OPC UA channel trust
must also admit the peer before the handoff can run; neither ticket authorities
nor the application's peer list implicitly populate the external CA list.
The provider rejects CA certificates used as device leaves, validates usage and
revocation without error overrides, and requires both the approved product
instance URI and DCA application URI in the leaf's URI subject alternative names.
An unavailable validator or denied approval propagates an error. Revocation and
validity failures also reject the handoff instead of selecting ticket fallback.

An approved inbound DCA enters the existing shared application database and
candidate lifecycle. An existing application record must already belong to
that product's DCA; approval cannot take over an unrelated application.
`GetManagers` is available before software approval, while certificate issuance
and managed-application registration retain the existing software gate.
After admission, persisted lifecycle authorization governs the DCA, as with
ticket-based admission. Hosts use the existing lifecycle operations to change
software approval and application ownership.

For a host that issues the external DCA credential, `ICertificateGroupWithApprovedUriSans`
adds explicitly approved URI SANs while still requiring the application URI in
the CSR. `ICertificateGroupWithAuthenticatedSigningRequest` instead uses only
the subject and SANs approved by the host. The host must bind authentication
and approval to the exact CSR. The issuer verifies the DER encoding, SHA-2
signature and key type; it does not authenticate the device, approve enrollment
or admit the certificate to the registrar. Neither capability is exposed by
the Part 12 signing services. See [FDO onboarding](OnboardingFdo.md)
for an adapter that implements this handoff.

The typed client uses the already installed external DCA credential. First
obtain the configured managers without requesting application certificates:

```csharp
PullDcaExternalAuthenticationResult discovery =
    await workflow.RunExternalAuthenticationAsync(
        registrar, [], cancellationToken: ct);
```

The host completes any required software update through the advertised manager.
It can then call `RunExternalAuthenticationAsync` with its configured
`ArrayOf<PullDcaManagedApplication>`. Registration, certificate requests,
receipts, installation and signing recovery use the same Part 12 path as
ticket-based pull. This entry point does not call `ProvideIdentities`, activate
a different identity or replace the externally installed DCA certificate.

Registrar push evaluates the actual peer through the same provider before
requesting tickets. Accepted external evidence bypasses `RequestTickets` and
retains its original certificate and product identity through enrollment and
recovery. Before effects, push rechecks external approval, the original DCA
application relation and software status. An explicit approval denial is not a
request to try ticket authentication instead. The secret-store enrollment
provider retains ticket checkpoints in version 1 and external-only checkpoints
in version 2; version 2 has no ticket payload or signed envelope. Both are read
by the current provider. Older providers cannot read external checkpoints, so
do not downgrade a host with an unfinished external enrollment.

Direct hosts can construct `ExternalAuthenticationProvider` with their
certificate manager and policy. A separately supplied adapter can instead
implement `IDeviceRegistrarExternalAuthenticationProvider` and register it with
`AddDeviceRegistrarExternalAuthenticationProvider`. It must enforce equivalent
issuer, URI and approval checks.
