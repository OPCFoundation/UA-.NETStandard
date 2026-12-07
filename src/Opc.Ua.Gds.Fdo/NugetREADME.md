<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OPC UA GDS FDO enrollment

This opt-in package adapts FIDO Device Onboard (FDO) Device and Owner
enrollment callbacks for OPC UA GDS. It stays on the preview channel even when
base GDS ships a stable release. The package targets .NET 10 and .NET 11 and uses
`Fdo` `0.2.1-preview`. Base GDS does not depend on it and still supports .NET
Framework 4.8, which cannot consume Fdo's .NET Standard 2.1 asset.

FDO 2.0 is the default in the sample. FDO 1.1 uses the paired `opcua.dca`
ServiceInfo module. A standalone Device can import a previously installed
initial credential through a host-authorized provisioning provider, without
running Device Initialize again or replacing the FDO credential.

See the [onboarding guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/Onboarding.md#fdo-onboarding-for-opc-ua-gds)
for trust and deployment requirements and the
[sample](https://github.com/OPCFoundation/UA-.NETStandard/tree/master/samples/Gds/FdoOnboarding)
to run the Device, Owner, Rendezvous and OPC UA registrar on one machine.
