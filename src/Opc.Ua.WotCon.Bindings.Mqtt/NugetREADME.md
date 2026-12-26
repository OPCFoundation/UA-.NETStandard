<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OPC UA WoT Connectivity — MQTT Executor

`OPCFoundation.NetStandard.Opc.Ua.WotCon.Bindings.Mqtt` executes MQTT WoT Connectivity binding forms compiled by the MQTT planner in `Opc.Ua.WotCon.Bindings`.

It uses MQTT 5 publish/subscribe with bounded QoS, topic and payload sizes,
and read timeouts. Actions publish only; the executor does not implement a
response-topic RPC. The MQTT client factory is injectable.

## Transport security

- An `mqtts://` href always enables TLS and defaults to port 8883; an `mqtt://` href stays explicit plaintext (port 1883). There is no silent plaintext downgrade.
- Username / password credentials, the TLS client certificate and the TLS trust anchors are resolved through the registered `IWotCredentialProvider`. A form that declares a security scheme fails closed (the connection is refused) when the provider resolves no credential.
- Username / password credentials are refused over a plaintext `mqtt://` connection unless `MqttWotBindingOptions.AllowCredentialsOverPlaintext` is set for an explicitly accepted plaintext deployment. `ValidateServerCertificate` controls broker-certificate validation for `mqtts://`.
- To connect to an address already approved by your application, configure
  `MqttWotBindingOptions.PinnedAddressResolver`. The executor applies the same
  endpoint policy to the original authority and the numeric address, then
  dials the address without resolving the hostname again. For TLS it retains
  the original broker name for server-name indication and certificate
  validation. If the policy has an exclusive host allow list, include both
  the broker authority and its approved numeric address. The resolver cannot
  be combined with `StreamProvider`.

Register it with `builder.AddMqttWotBinding(...)`.

The package uses MQTTnet 4.3.7 on `net48` and MQTTnet 5.2 on `net10.0` and
`net11.0`. `MqttWotBindingOptions.StreamProvider` is available only on the
modern targets because MQTTnet 4 does not expose that hook. `MaximumPacketSize`
advertises the MQTT 5 packet bound independently of the application payload
limit on every target. NativeAOT does not apply to the `net48` asset.

The MQTT planner and common binding contracts are supplied by
`OPCFoundation.NetStandard.Opc.Ua.WotCon.Bindings`.

See the [WoT protocol bindings guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/WotBindings.md).
