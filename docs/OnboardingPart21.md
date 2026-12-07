<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Part 21 requirements and implementation boundaries

[Device onboarding guide](Onboarding.md)

The SDK provides **Full** support for the Part 21 pull and push onboarding
workflows (see the [published specification support matrix](Profiles.md#published-specification-support-matrix)).
The in-memory
key-pair recovery fixture demonstrates reuse of retained credentials after
recreating the Session and recovery adapter. Implementers supply protected,
durable production storage and credential installers. The in-memory fixture
does not demonstrate process-restart durability or production storage
protection. Distributed ownership and software installation remain host
responsibilities. The external-authentication provider supplies the handoff;
FDO itself remains external.

The provisionable-device factory uses the shared Part 22 `Resources` manager.
For same-runtime replacement without reinitializing the managed applications,
see [Replace a provisionable device's node manager](OnboardingDevice.md#replace-a-provisionable-devices-node-manager).
Registrar push uses the configured certificate type by default. The host can
select a different advertised type for each managed application.

The following map covers
[OPC 10000-21 v1.05.04](https://reference.opcfoundation.org/specs/OPC-10000-21/v1.05.04/).
It identifies implementation and regression sources, not certification or
results for a particular build. Optional Part 12 `ConfigurationFile` limits
are listed separately.

| Requirement | Implementation | Regression sources and remaining boundary |
|---|---|---|
| §§4.2.2, 4.3.2: software approval before operational provisioning | `DeviceRegistrarRuntime`, lifecycle providers, `IPullDcaSoftwareUpdateProvider` | `ProvideIdentitiesRuntimeTests`, `PullDcaWorkflowTests`, `PullRegistrarIntegrationTests`; the connected fixture exercises approval roles and issuance gates, not software-manager execution or a device endpoint gate; remote execution remains required |
| §§4.3.3, 7.2: DCA and managed-application credentials | `PullDcaWorkflow`, generated certificate-directory proxies, application-specific authorization | `PullDcaWorkflowTests`, `ApplicationsNodeManagerOnboardingTests`, `PullRegistrarIntegrationTests`; the connected fixture exercises one DCA's issuance, local installation and new-channel proof; connected multi-application setup and remote execution remain required |
| §§4.3.6, 7.3: security reset and return to onboarding | `ProvisionableDeviceSecurity`, retained configuration owner, concrete installer and existing `IServerConfigurationResetProvider` path | `ProvisionableDevicePushChannelTests.ConcretePushActivatesCertificateAndRecoversAcrossHostRestartAndFactoryReset` covers installed-certificate recovery, factory reset and a replacement registrar; the test's presence does not assert a passing run |
| §§5.1-5.3, 7.1: exact device/composite identity and private-key proof | `OnboardingIdentitySelector`, scoped identity trust, actual-channel registrar authorization, `OnboardingPushIdentityValidator` | `OnboardingIdentitySelectorTests`, `OnboardingIdentityTrustProviderTests`, `DeviceRegistrarRuntimeTests`, `OnboardingPushIdentityValidatorTests`; discovery alone never proves possession |
| §6.4: source-dependent ticket authority trust | `OnboardingTicketValidator`, `OnboardingTicketTrustProvider` | `OnboardingTicketValidatorTests`, `OnboardingTicketTrustProviderTests`; online authority-revocation services are not supplied by these adapters |
| §7.2 and Part 12 §§7.9.5, 7.9.8: request retry and certificate recovery | Public signing receipts, retained signing keys, protected key-pair checkpoints and bounded replacement of consumed key-pair requests | `PullDcaWorkflowTests`, `DevicePullSigningRecoveryTests`, `DevicePullReceiptRetryTests`, `DevicePullResetGenerationTests`, `ProvisionableDevicePullInstallationRecoveryTests` and `PullRegistrarIntegrationTests.KeyPairRecoveryInstallsRetainedCredentialsOnARecreatedSession` |
| §7.3: push provisioning, first registrar and installed trust | device security transition provider, standard push authorization and transaction completion, generated-client processor with separate trust/certificate apply connections, secret-store enrollment journal, retained singleton scope and connected registrar/device samples | processor fixtures cover managed Client, Server and ClientAndServer paths; Server paths require host-authoritative endpoint metadata and two fresh-channel certificate proofs. `ConnectedManagedApplicationRecoveryTests.InterruptedManagedRotationReopensFilesAndResumesOnlyRetainedCertificate` covers process-durable recovery through two live servers, and `ProvisionableDevicePushChannelTests.ConcretePushActivatesCertificateAndRecoversAcrossHostRestartAndFactoryReset` covers DCA restart/reset. These fixtures are authored; this map does not assert their execution results. |
| §7.4: alternate authentication/FDO | Dedicated CA validation and configured product/DCA approval through `IDeviceRegistrarExternalAuthenticationProvider`; typed external pull and registrar push reuse the shared registrar/Part 12 lifecycle | The registrar tests cover the handoff, including software approval and committed enrollment receipts on live OPC UA channels. The separate [FDO demo](../samples/Gds/FdoOnboarding/README.md) runs enrollment and DCA installation through the external FDO library. It does not establish interoperability with another FDO implementation |
| §§8.1-8.2: signed JSON tickets and String-subtype `EncodedTicket` | `OnboardingTicketWriter`, ticket validator, standard model and strict-UTF-8 compatibility wrappers | writer, validator, onboarding-client and stack-generation fixtures; vendor-specific unprotected metadata is not interpreted and cannot extend signing-certificate validity |
| §§9.2.2-9.2.8: registrar methods and application ownership | registrar runtime, async bindings, shared GDS database and certificate authorization | `DeviceRegistrarRuntimeTests`, `ProvideIdentitiesRuntimeTests`, `ApplicationsNodeManagerOnboardingTests`; database/lifecycle publication is not a distributed transaction |
| §§9.2.9-9.2.15: administration, managed authorities and restricted audit delivery | ticket administration bindings, managed authority file services, `DeviceRegistrarAuditReporter` | administration, authority-list and audit-reporter fixtures; connected authorized/unauthorized event delivery still needs remote execution |
| §§6.4, 9.2.11-9.2.12: accepted ticket retention across restart | `FileSystemTicketStore`, `AddFileSystemOnboardingTicketStore` | `FileSystemTicketStoreTests`; one instance owns the path, and remote execution remains required |
| §§9.3.1-9.3.5: provisionable resource, singleton layout, tickets and registrar endpoints | `ProvisionableDeviceRuntime`, `ProvisionableDeviceNodeManagerFactory`, lifecycle override routing, `AddProvisionableDeviceApplications` and generated node bindings | `ProvisionableDeviceResourcesIntegrationTests` covers connected composition, same-runtime replacement and remove/re-add across pinned retirement. |

[Section 8.1](https://reference.opcfoundation.org/specs/OPC-10000-21/v1.05.04/8.1)
permits vendor-specific unprotected metadata, including an RFC 3161
timestamp; it does not define a standard timestamp field or require that
extension. This validator verifies the signature and the signer's current
certificate trust without interpreting such metadata. A host that needs
timestamp-based historical validation must supply that policy explicitly,
not assume that an unprotected timestamp changes the accepted validity
period.
[Section 7.4](https://reference.opcfoundation.org/specs/OPC-10000-21/v1.05.04/7.4)
allows external authentication, including an FDO handoff, as an alternative
to OPC UA ticket/identity authentication. It does not make an FDO stack a
dependency of the ticket-based pull and push paths described here. The registrar
handoff is implemented through the configured provider and does not fabricate
a ticket when the external service has authenticated the device.

The published model associates `EncodedTicket` with **Onboarding Ticket Reader**,
`DeviceRegistrarType` with
[**Onboarding Registrar PullManagement**](https://profiles.opcfoundation.org/conformanceunit/4437),
and `ProvisionableDeviceType` with **Onboarding Server PushManagement**.
The [UACore 1.05 conformance-unit catalog](https://profiles.opcfoundation.org/api/conformanceunit/?pg=171&rs=1)
also defines the corresponding DCA-client, registrar-client, and administration
units. All six onboarding records currently have Draft status; a published
Part 21 specification does not make these catalog records released profiles.

| Conformance unit | Role and implementation boundary |
|---|---|
| [Onboarding Ticket Reader](https://profiles.opcfoundation.org/conformanceunit/4441) | Ticket validation; timestamp and revocation boundaries are identified above |
| [Onboarding Registrar Administration](https://profiles.opcfoundation.org/conformanceunit/4440) | Registrar administration model, managed authorities and restricted audit delivery |
| [Onboarding Registrar PullManagement](https://profiles.opcfoundation.org/conformanceunit/4437) | Device-facing registrar server methods and issuance authorization |
| [Onboarding Client PullManagement](https://profiles.opcfoundation.org/conformanceunit/4438) | DCA pull workflow, retained key/request recovery and application provisioning |
| [Onboarding Registrar PushManagement](https://profiles.opcfoundation.org/conformanceunit/4439) | Registrar client orchestration; validated session capture and certificate operations alone are insufficient |
| [Onboarding Server PushManagement](https://profiles.opcfoundation.org/conformanceunit/4436) | Provisionable device, credential endpoint transition, singleton restrictions and reset |

These are coverage targets, not declarations of conformance. The catalog's
including-profile queries currently return no entries for these six records,
so they do not supply a released parent profile whose mandatory dependencies
can be expanded. This does not waive any requirements in Part 21 or the Part 12
certificate-management services it uses. Pending test execution is a validation
status, not proof of a missing behavior; the source gaps identified above remain
the reason for the Partial rating. The external certificate handoff does not
establish FDO protocol interoperability.
