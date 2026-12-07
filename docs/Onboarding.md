<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC UA device onboarding

Use the OPC UA GDS onboarding APIs to validate device identities and install a
Device Configuration Application (DCA) certificate. See the [GDS developer
guide](GDS.md) for directory and certificate management or the
[onboarding sample](../samples/Gds/README.md) for a runnable deployment.

## Configure onboarding

| Task | Guide |
| --- | --- |
| Register, validate, persist, or sign onboarding tickets | [Onboarding tickets](OnboardingTickets.md) |
| Set up the registrar runtime, identity providers, scheduler, or auditing | [Device registrar](OnboardingRegistrar.md) |
| Request a certificate from the registrar or recover a pull request | [Pull DCA](OnboardingPull.md) |
| Enroll a device from the registrar and configure its managed applications | [Registrar push](OnboardingPush.md) |
| Host a provisionable device, install credentials, or reset security | [Provisionable device](OnboardingDevice.md) |

## OPC 10000-21 OnboardingClient

Start with [registering and validating tickets](OnboardingTickets.md) for the
`OnboardingClient` API and its ticket format.

## External authentication certificate handoff

[Use an externally installed DCA certificate](OnboardingExternalAuthentication.md)
when a service outside OPC UA authenticates the device and installs its credential.

### FDO onboarding for OPC UA GDS

[Configure FDO 1.1 or 2.0](OnboardingFdo.md) to enroll through the opt-in GDS adapter.

## Part 21 requirements and implementation boundaries

[Review Part 21 support and host responsibilities](OnboardingPart21.md).

## Replace a provisionable device's node manager

[Replace the node manager](OnboardingDevice.md#replace-a-provisionable-devices-node-manager)
without reinitializing the device runtime or its managed applications.
