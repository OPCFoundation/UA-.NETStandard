<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Server support for OPC UA AI Model Management

A node manager that publishes the model catalogue, datasets, deployments and inference endpoints, routes `Invoke` to an `IInferenceBackend`, runs learning jobs, and streams model artefacts through the standard file-transfer types.

Part of the [OPC UA .NET Standard](https://github.com/OPCFoundation/UA-.NETStandard) stack.

Remote inference requires an authenticated user by default. The host can
restrict each deployment with the `AIInference` authorization decision.
`AIOptions.AllowAnonymousInference` is an explicit test-host opt-in and
does not override node permissions.

The request writer's `Close` seals an inference transfer. Only a `Ready`
exchange can execute. Check its terminal state and failure properties even
when `Execute` reports acceptance. See the
[AI guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/AI.md)
for expiry, capacity and cancellation behavior.

> **Draft.** The *OPC UA - AI Model Management and Inference* companion
> specification is a working draft. Its namespace URI and every NodeId are
> provisional, and every ObjectType and BrowseName can change when the working
> group publishes.

## Documentation

See the [AI Model Management guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/samples/AI/README.md)
for the example: `ModelManagementServer` publishes a catalogue and
routes inference, and `ModelManagementClient` walks it.

`AddAI` captures the deployment settings and binds each enabled deployment to
one provider. Configure the provider's execution site and the publisher, name
and version of the model it serves. The first configured model is the deployment
target. A missing required provider, missing model, or conflicting fallback
configuration fails before the node manager is created.

Exact synchronous inline fallback is off by default. It requires two distinct
local providers implementing `IInlineFallbackPrimary` and `IInlineFallbackTarget`
and an explicit `ExactInlineFallbackJurisdiction` matching both declarations.
The result reports the alternate's actual retained model, never a configured model alias.

Register `InferenceBackends` to use application providers with `AddAI`, or
construct an `AIServiceDefinition` directly and pass it to `AINodeManager`.
An application can also register that definition as a singleton before calling
`AddAI`. The application retains ownership of its providers. Changing options
after admission does not change an existing deployment; create a new definition
to change its binding.

## License

MIT (`SPDX-License-Identifier: MIT`)
