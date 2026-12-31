<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# AI Model Management developer guide

The `Opc.Ua.AI`, `Opc.Ua.AI.Server`, `Opc.Ua.AI.Client`, and
`Opc.Ua.AI.Inference` packages implement the draft
*OPC UA — AI Model Management and Inference* companion specification in .NET.

> **Draft.** The namespace `http://opcfoundation.org/UA/AI/` and every NodeId
> in it are provisional until the working group publishes the specification.

AI Model Management exposes model sources, models, datasets, deployments, and
inference methods through OPC UA. Clients can discover available resources and
read provenance and trust-boundary metadata. They can also invoke `Invoke` or
`InvokeAsync` and transfer large artefacts with standard file-transfer types.

## Contents

- [Packages](#packages)
- [Model](#model)
- [Minimal hosted server](#minimal-hosted-server)
- [Hosting API](#hosting-api)
  - [`AIOptions`](#aioptions)
  - [`InferenceBackendOptions`](#inferencebackendoptions)
- [Client surface](#client-surface)
- [Inference backends](#inference-backends)
- [Invocation inputs and parameters](#invocation-inputs-and-parameters)
- [Example](#example)
- [Limitations](#limitations)
- [See also](#see-also)

## Packages

| Package | What it gives you | Depends on |
|---|---|---|
| `OPCFoundation.NetStandard.Opc.Ua.AI` | Source-generated AI model — ObjectTypes, ReferenceTypes, DataTypes, enums, node states and model loader | `Opc.Ua.Core` |
| `OPCFoundation.NetStandard.Opc.Ua.AI.Server` | `AINodeManager`, `AIOptions`, fallback reporting, transfer and job support, and `AddAI` hosting extensions | `Opc.Ua.AI`, `Opc.Ua.Server`, `Opc.Ua.AI.Inference` |
| `OPCFoundation.NetStandard.Opc.Ua.AI.Client` | `AIClient`, `AIClientFactory` and `AddAIClient()` DI registration | `Opc.Ua.AI`, `Opc.Ua.Client` |
| `OPCFoundation.NetStandard.Opc.Ua.AI.Inference` | `IInferenceBackend`, `ChatClientInferenceBackend`, `RestChatCompletionsBackend`, credential resolvers and backend options | `Opc.Ua.AI`, `Microsoft.Extensions.AI` |

The AI libraries target modern .NET TFMs used by the sample (`net10.0`
and `net11.0`). The inference assembly intentionally has no Azure,
OpenAI or other vendor SDK dependency.

## Model

The Server publishes one AI root below the Server object. The root contains:

- Model sources
- Deployments
- Models
- Datasets (when an application provides a local publication)
- Jobs

### Local Dataset publication

An application can register one `AILocalDatasetPublication` singleton alongside
`AddAI`, or pass it directly to `AINodeManager`. With no registration, the
server publishes no Dataset instance. The application supplies the immutable
identity and version, provenance, sample count, exact owner username, artifact
bytes (up to 1 MiB), and expected SHA-256. The node manager checks the digest
against its owned copy before publishing the real `DatasetType` instance under
`AiModelManagement/Datasets`. Only the identity, version, source kind, sample
count and verified digest are published; no bytes or locator are served.

Native Browse and Read require a current SignAndEncrypt username session for
that owner and must also pass the server's ordinary permissions. The
application must revoke the publication before withdrawing the Dataset or
reassigning its owner account. `Revoke` takes effect at the next authorization
check, including on direct reads of known NodeIds. Operations already
authorized may be in flight. Manager shutdown also ends the binding. A
publication cannot be reactivated, moved to another manager, or replaced in a
running manager. Start a fresh manager with a new publication for a new
generation; previous instance NodeIds are not reused.

Publication neither creates learning jobs nor adds `TrainedOn` references.
It does not enable collection, training, promotion or catalog retrieval.

### Static local evaluation publication (frozen model)

Register one `AILocalEvaluationPublication` alongside `AddAI`, or pass it to
`AINodeManager`, with the same local Dataset publication and its exact owner
username. No runs are published without registration. Startup refuses the
registration if the active NodeSet lacks the evaluation placeholder or the
report does not match the owned Dataset and configured on-server primary Model.

Supply a UTF-8 JSON report and its expected SHA-256. The report contains
`model` and `dataset` objects (each with `id`, `version`, and hex `sha256`)
and a `runs` array. The model ID is `publisher/name:version`; the application
attests that the reported measurements are for those exact artifacts. Each run
supplies a unique `id`, a UTC `completedAt` timestamp ending in `Z`, and a
`measurements` array. Each measurement supplies `name`, `value`, and `unit`
(empty if dimensionless); thresholded measurements also supply `threshold` and
`comparison` (`>=`, `<=`, `>`, `<`, or `==`). Limits are 128 KiB per report,
16 runs, and 64 measurements per run.

The server verifies the immutable report copy and publishes `EvaluationRunType`
instances under the primary Model, grouped under `Evaluations`. Only
thresholded measurements appear in `Metrics`; `Passed` is true only when at
least one thresholded measurement is present and all pass. The current
SignAndEncrypt Dataset owner alone can browse and read the runs. Dataset
revocation withdraws access. The server does not serve the report or set
`ReportUri`, execute an evaluation, or grant invocation or promotion rights.

### Deployments

Each deployment describes where inference runs and identifies its model
source. It also records egress permission, input-retention status, and the
maximum inline payload size.

Two properties are especially important:

- An inference result includes `ModelUsed`, so callers can tell whether the
  primary model or a degraded fallback answered.
- `CredentialReference` is a name only. An `ICredentialResolver` resolves the
  credential value inside the Server process. The address space contains only
  the reference name, never the credential value.

Large payloads use the standard Part 5 `FileType` transfer flow. Asynchronous
inference jobs use the Part 10 program lifecycle so clients can monitor state
instead of polling a private API.

## Minimal hosted server

`AddAI` registers the node manager, options and default backend composition.
The host supplies the `IChatClient` through `IChatClientFactory`; that keeps
vendor packages in the host and out of `Opc.Ua.AI.Inference`.

```csharp
using Microsoft.Extensions.Hosting;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using Opc.Ua.AI.Server.Hosting;
using Opc.Ua.Server.Fluent;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

builder.Services.AddRestChatCompletionsAIChatClientFactory();

builder.Services
    .AddOpcUa()
    .AddServer(options =>
    {
        options.ApplicationName = "AIServer";
        options.ApplicationUri = "urn:localhost:OPCFoundation:AIServer";
        options.AutoAcceptUntrustedCertificates = true;
        options.EndpointUrls.Add("opc.tcp://localhost:62640/AIServer");
    })
    .AddAI(
        ai => builder.Configuration.GetSection(AIOptions.SectionName).Bind(ai),
        backend => builder.Configuration
            .GetSection(InferenceBackendOptions.SectionName)
            .Bind(backend),
        fallback => builder.Configuration
            .GetSection(InferenceBackendOptions.FallbackSectionName)
            .Bind(fallback));

using IHost app = builder.Build();
await app.RunAsync().ConfigureAwait(false);
```

`AddRestChatCompletionsAIChatClientFactory()` is the sample-friendly factory:
it creates an `IChatClient` over the configured OpenAI-compatible endpoint
without adding a vendor SDK. A production host can instead register its own
`IChatClientFactory`. That factory can create `IChatClient` instances for
Azure, OpenAI, Ollama, or an on-device runtime.

The direct construction path remains available for hosts that do not use the
generic hosting stack:

```csharp
var backends = new InferenceBackends(primaryBackend, fallbackBackend);
var factory = new AINodeManagerFactory(
    backends,
    Options.Create(new AIOptions()),
    Options.Create(new InferenceBackendOptions()));
```

## Hosting API

The extension method on `IOpcUaServerBuilder` is:

| Method | Purpose |
|---|---|
| `AddAI(Action<AIOptions>?, Action<InferenceBackendOptions>?, Action<InferenceBackendOptions>?)` | Registers `AINodeManagerFactory`, `AIOptions`, primary and fallback `InferenceBackendOptions`, an `InferenceBackends` singleton, and the OPC UA node-manager registration |

`AddAI` composes the backend from `InferenceBackendOptions.Kind`:

- `ChatClient` (default) creates `ChatClientInferenceBackend` from
  `IChatClientFactory`.
- `RestChatCompletions` creates `RestChatCompletionsBackend` directly for
  endpoints whose wire contract is the OpenAI-compatible REST shape.

### `AIOptions`

| Property | Purpose |
|---|---|
| `PrimaryDeploymentId` / `FallbackDeploymentId` | Deployment identifiers published in the address space |
| `EnableFallback` | Publishes the fallback deployment and `FallsBackTo` reference |
| `EnableCatalogue` | Publishes the configured inference endpoint under `Sources` |
| `EnableLearningLoop` | Publishes a `LearningJobType` node for ground-truth sample accounting |
| `TransferExpiry`, `MaxTransferSize`, `MaxConcurrentTransfers`, `TransferInferenceTimeout` | Bounds for chunked transfers |
| `AsyncInferenceDelay`, `MaxRetainedJobs` | Bounds and timing for asynchronous inference jobs |
| `SourceId` | Identifier of the model source |

`MaxRetainedJobs` counts running and completed jobs. At capacity, a new job
replaces the oldest completed job. If all slots are busy, `InvokeAsync` returns
`BadTooManyOperations` without starting more work.

`RequestSize` is an estimate, not a reservation. `BeginTransfer` declines an
authorized request when all exchange slots are occupied, returning `Good`,
`Accepted=false` and a null transfer identifier. `MaxTransferSize` bounds the
actual file extent, including writes made after repositioning. A successful
admission records the submitting session and publishes `ExpiresAt`. Closing the
request writer changes `Building` to `Ready` and seals the bytes. `Execute`
accepts only `Ready`. A retry during or after execution returns `Good` with
`Accepted=false` and leaves the result unchanged. Check `State`, not just
`Accepted`, for the outcome. A provider failure after admission is reported
through `Failed`, `FailureStatusCode`, `FailureCategory` and `LastError`.

`AbortAsync` changes a `Building` or `Ready` transfer to `Cancelled`. The host
cannot cancel a running provider and reports `BadNotSupported` without discarding
its work. Aborting a terminal transfer returns `false`. `TransferExpiry` must fit
a positive timer interval of 1 to 4,294,967,294 milliseconds. Idle requests
expire without a second admission. The deadline is renewed while executing and
fixed on completion, failure or cancellation. A later admission can reclaim an
expired exchange.

Use `AIClient.EnumerateSourcesAsync` to find endpoints. A configured model is
not a catalog import. `AIModelSnapshot.ImportedVersionId` refers to the exact
catalog Version linked by `ImportedFrom`, not an inference endpoint. `Publisher`
is a string identifier. The snapshot's `Name` is the text of the model's
`LocalizedText` value.

`ListModels` matches a literal, case-sensitive substring of the model name.
It orders entries by publisher, name and version in Unicode code-point order.
Pass the same filter and the returned continuation point to fetch the next page.
If the inventory changes or the server restarts, discard the previous pages and
start again after `Bad_ContinuationPointInvalid`.

When `EnableLearningLoop` is true, `AINodeManager` publishes one
`LearningJobType` under `LearningJobs`. Host-level coordinators report
ground-truth corrections through `RecordLearningSampleAsync(sampleId,
sampleKind)`. The stable `sampleId` makes retries idempotent, and
`AILearningSampleKind.Negative` counts empty or retracted observations exactly
as positive examples count.

### `InferenceBackendOptions`

| Property | Purpose |
|---|---|
| `Enabled` | Enables the backend; most useful for disabling fallback |
| `Kind` | `ChatClient` or `RestChatCompletions` |
| `EndpointUri`, `ChatCompletionsPath`, `ProbePath` | Endpoint and paths for REST-shaped clients |
| `Authentication`, `CredentialReference`, `ApiKeyHeader`, `CredentialDirectory`, `TokenAudience` | Server-to-backend authentication |
| `Site`, `DataJurisdiction`, `EgressPermitted`, `RetainsInput` | Trust-boundary metadata published to clients |
| `MaxInlinePayloadSize` | UInt32 inline `Invoke` payload limit; zero permits only an explicitly chosen transfer |
| `Models` | Configured model catalogue entries |
| `AcceptedModelAliases` | Extra case-sensitive names the service may report for the configured model on inline `Invoke` |

If you dispatch to `weld` and the provider reports `weld-2026-01` for that
same artifact, set `backend.AcceptedModelAliases.Add("weld-2026-01")` in
the backend configuration before startup. The server snapshots each backend's
aliases independently. `ModelUsed` and its identity still refer to the configured
model. By default, only the configured name is accepted. Do not list a different
model or version as an alias; use an explicit answering target for substitutions.

Cloud deployments require an explicit `EgressPermitted = true` at admission.
Encryption does not replace that opt-in. Before sending input, the server
checks the selected deployment's current location and egress declaration
against the admitted provider binding. A refusal sends no payload and
does not identify a model as having answered. This check does not change
the provider's separate `RetainsInput` declaration. Leave `RetainsInput` at
its default of `true` when the provider does not establish its retention policy.

## Client surface

`AddAIClient()` mirrors the other companion-family client extensions. It
registers an `AIClientFactory` and a
`Func<CancellationToken, Task<AIClient?>>` over the managed session.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Opc.Ua;
using Opc.Ua.AI.Client;
using Opc.Ua.Client;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

builder.Services
    .AddOpcUa()
    .AddClient(options =>
    {
        options.ApplicationName = "AIClient";
        options.ApplicationUri = "urn:localhost:OPCFoundation:AIClient";
        options.AutoAcceptUntrustedCertificates = true;
    })
    .AddDiscoveryAndConnect(options =>
    {
        options.DiscoveryUrl = "opc.tcp://localhost:62640/ModelManagementServer";
        options.SecurityMode = MessageSecurityMode.SignAndEncrypt;
        options.SecurityPolicyUri = SecurityPolicies.Basic256Sha256;
    })
    .AddAIClient();

using IHost app = builder.Build();
await app.StartAsync().ConfigureAwait(false);

var createClient = app.Services
    .GetRequiredService<Func<CancellationToken, Task<AIClient?>>>();
AIClient? client = await createClient(CancellationToken.None)
    .ConfigureAwait(false);

if (client is null)
{
    Console.WriteLine("The Server does not implement AI Model Management.");
}
```

For one-off code, `AIClient.TryCreate(session)` is the direct fallback
when you already own an `ISession`.

## Inference backends

`IInferenceBackend` is the server-side contract: list models, invoke a model
and probe reachability. Two implementations ship:

- `ChatClientInferenceBackend` wraps `Microsoft.Extensions.AI.IChatClient`.
  This is the default. Hosts can pair it with any SDK or local runtime that
  implements the abstraction. The OPC UA address space stays unchanged.
- `RestChatCompletionsBackend` speaks the OpenAI-compatible REST
  chat-completions contract directly. Use it when that REST shape is the actual
  wire contract and no `IChatClient` is available.

Both hosted and on-device deployments use the same OPC UA nodes. Their
configuration identifies the endpoint, credentials, data jurisdiction, and
egress.

### Retain the model that answered a local inline call

An OnServer backend can opt into exact attribution by implementing `IInlineInferenceBackend`.
Pair its result with the `InferenceAnsweringTarget` selected for actual execution before the
provider can rebind its configured alias. The AI node manager then publishes a read-only
producing model and sets `ModelUsed` without consulting live `UsesModel`.

An in-process consumer uses `IRetainedInferenceModelSource` from `Opc.Ua.AI` on the same
producer. Pass the accepted result's `ModelUsed` to `TryGetRetainedInferenceModel`, keep the
handle with the consuming result, and use `CopyIdentity()` for the five captured facts. An
unknown NodeId is not evidence; do not fall back to looking up the current `UsesModel`.

If an unheld answering node was deleted or replaced, the producer discards the stale cache
entry. Without a consumer it publishes the answer under a fresh NodeId on the same call. With
a registered consumer it rejects that first stale call with `BadInvalidState` rather than offer
the replacement for adoption. The next call can publish a fresh instance.

The handle is a metadata snapshot, not evidence that a specific caller owns a result. The producer
can return the same handle for multiple calls that used the same target. Keeping the handle does
not keep its `ModelType` published: the host must retire dependent results before removing or
replacing that node or withdrawing the producer's route. There is no lifetime guarantee across
restart. The exact generated `Invoke` returns `ModelUsedIdentity` from that same handle and
preserves the provider's finalization `ResultTimestamp`. This path does not activate a target,
change `UsesModel`, or apply to legacy, fallback, transfer, or job inference.

#### Hold a retained model for a dependent result

An in-process consumer that must outlive one accepted synchronous call registers one
`IRetainedInferenceModelConsumer` with the hosted AI services. The local inline, exact
`FallBackTo` and `HoldLast` producers invoke it only after the exact operation is authorized
and its immutable answering target has been published. Stage the dependent inside that callback.
When `TryAcquireHold` succeeds, its completion callback runs once. Publish the dependent only
on acceptance. For a dispatched Call, the server checks the request lifetime after fitting the
entire response to the byte budget. Cancellation, expiry or an oversized response aborts all
provisional adoptions, even if an earlier method succeeded. On abort, retire the staged dependent
before the producer releases its hold. Disposing the invocation inside the consumer declines
adoption without rejecting the inference result.

Completion callbacks must finish synchronously and must not throw. If a callback throws, the
server logs the failure and continues notifying the other consumers. The exception does not
change the Call result or replace the original service error.

```csharp
public ValueTask OnRetainedInferenceModelAsync(
    RetainedInferenceModelInvocation invocation,
    CancellationToken cancellationToken)
{
    var pending = CreatePendingResult(invocation.Model);
    if (!invocation.TryAcquireHold(accepted =>
    {
        if (accepted)
        {
            pending.Publish();
        }
        else
        {
            pending.Retire();
        }
    }, out IRetainedInferenceModelHold? hold))
    {
        pending.Retire();
        throw new InvalidOperationException("The exact model route is no longer available.");
    }

    pending.ModelHold = hold;
    return ValueTask.CompletedTask;
}

public ValueTask RetireRetainedInferenceModelsAsync()
{
    RetireAllDependentResults();
    return ValueTask.CompletedTask;
}
```

The producer seals the one-shot capability when the callback returns. It then rechecks the
session, Call permissions, method executability and host policy. The Invoke timeout includes
time spent in the consumer. For `FallBackTo`, both the original and answering methods must still
be authorized. A held answer is discarded if the deployment no longer permits `HoldLast`.
Raw `ModelUsed` NodeIds, copied metadata, stale callbacks and the public source
interface cannot create holds. The server checks that requests resolve to the original producer
and the exact published `ModelType` instance. Reusing its NodeId does not transfer that identity.

While a hold is live, the server rejects node replacement or deletion, manager removal or
handoff, and namespace withdrawal before changing the route. A rejected teardown leaves the
local dataset bound to its current owner. If a consumer throws during abort notification,
the server logs the failure and preserves the original Call outcome. Disposing the last hold permits
withdrawal. During ordered server shutdown the serving producer closes admission, drains pending
adoptions and calls `RetireRetainedInferenceModelsAsync` before withdrawal so the consumer can
retire its dependent results and release their holds. A staged replacement candidate never
invokes that method. If retirement fails or a hold remains, normal route publication still
refuses withdrawal. At final disposal, the master releases outstanding holds, logs their count
and disposes all managers before reporting accumulated preparation and disposal errors.
Disposing a hold afterwards has no effect.

A held `HoldLast` answer offers a hold only while its original `ModelType` node still resolves.
Ordinary authorized inline calls from the system context or a Sign-only session remain
metadata-only. So do hosts without
a registered consumer or the server's managed-node capability. Stock providers and async job
inference do not offer holds.

### Opt into local FallBackTo for synchronous Invoke

Register two distinct trusted in-process providers through `InferenceBackends` (or
`AIServiceDefinition`): an `IInlineFallbackPrimary` and an `IInlineFallbackTarget`. Enable
the fallback binding and set `AIOptions.ExactInlineFallbackJurisdiction` to one documented,
known jurisdiction matching both `DataJurisdiction` declarations exactly. The stock
`on-premises`, `unknown`, and empty labels are not enough. Both providers must be
`OnServer` with egress disabled. The alternate cannot retain input if the primary does not,
and must support the primary's inline size limit. Incompatible opt-in is a configuration error.
The host is responsible for verifying these declarations against its providers' behavior.

Only explicit primary unavailability before model execution permits a handoff. The server
checks the exact `FallsBackTo` reference, current residency, the request deadline, and the
same registered and authenticated `SignAndEncrypt` session's current permissions on both
deployments and methods. It passes the same body, media type and ordered typed parameters
under the original contract, with only the remaining timeout. Zero requests a 30-second
default. There is no retry or fallback chain.

`ModelUsed` and `ModelUsedIdentity` come from the alternate's actual immutable answering
target, not either configured `UsesModel` reference. This does not change `UsesModel`,
enable fallback for URI inputs, or change stock providers, jobs, or transfers.

### Opt into local HoldLast for synchronous Invoke

Supply an `IHoldLastInlineInferenceBackend` through the hosted `InferenceBackends` registration
or directly through `AIServiceDefinition`. Only a standalone primary `OnServer` deployment with
inline payloads enabled, egress disabled, and no fallback deployment advertises `HoldLast`.
Stock providers are unchanged. This option does not replay job, transfer, URI, or remote results.

The server issues an opaque receipt only for a complete fresh `Good`/`Stop` answer from a
provider-reported immutable target with a computed or verified SHA-256 digest. The provider owns
bounded, in-memory receipt storage and can decline retention. Offer a receipt only for the most
recent eligible result and only on explicit unavailability before dispatch. Evict receipts within
30 seconds; the server also rejects them after 30 seconds. Do not retain input bytes or serialize,
persist, or log receipts.

Reuse requires the original authenticated session and user, a `SignAndEncrypt` channel, current
permission on the deployment and method, and the same immutable target instance read from the
current provider binding.
The server hashes the effective inline body, exact media type, and ordered typed parameters.
Receipt keys support non-null Boolean and numeric scalar or one-dimensional Variants and nonempty
Int32 matrices; unsupported or ambiguous inputs can execute normally but cannot be held. The
key excludes the accepted timeout. The server checks the deadline again before disclosure; zero
selects a 30-second default. Error, cancellation, deadline expiry, and an unverifiable match
never replay an answer. A held answer keeps its original fields and production timestamp and
does not advance `LastSuccessAt`; `ModelUsed` is null if its original node no longer resolves.

## Invocation inputs and parameters

`Invoke` and `InvokeAsync` accept an inline `Payload` or a `PayloadUri`, but the
current server accepts inline payloads only. It returns `BadNotSupported` for
URI-only input rather than accepting it and running a backend with no request
body. An oversized inline request returns `BadInvalidArgument` with `BadOutOfRange`
on `Payload`. It creates no job or transfer. Use `BeginTransfer` explicitly for
a large body. An exchange carries no invocation options.

The server compares parameter keys by exact namespace URI and name before
checking support. Duplicate keys return `BadInvalidArgument` both on the
operation and on the `Parameters` input, without outputs or a job. The
string-keyed backend supports only namespace-zero options and returns
`BadNotSupported` for a unique key from another namespace.

Remote inference requires an authenticated user by default. This applies to
`Invoke`, `InvokeAsync` and `BeginTransfer`. The server checks the deployment
and method permissions and asks `IServerAuthorizationPolicy` for `AIInference`
on the deployment NodeId. An isolated test host can set
`AIOptions.AllowAnonymousInference = true`. This does not grant Call permission
or override the hosted server's anonymous read-only policy.

Before a queued job calls its provider, the server rechecks the original
session, owner, channel and current permissions. A refused job halts with
`LastError` and no provider call. Revocation does not cancel a provider that
has already started. A fallback dispatch requires permission on both targets.

Inference transfers belong to their creating session and identity. Every file
operation, including a new `Open`, checks that ownership; a file handle alone is
not authority. `Execute` also rechecks the original deployment and invocation
method's current permissions before backend dispatch. Authenticated job owners
can recover their retained jobs after reconnect within the same stable identity
domain; anonymous jobs remain session-bound. Other callers cannot read or modify
their payloads or receive their notifications. Server-produced response and
provenance properties remain read-only even to the owner.

Both built-in backends accept these parameters:

- `temperature`: 0 through 2
- `max_tokens`: positive integer
- `top_p`: 0 through 1

Clients can provide values as strings, built-in integer or floating-point
values, or booleans. Both backends convert values using the invariant culture
and forward them through these execution paths:

- Synchronous and asynchronous calls
- Fallback execution
- Oversized-transfer execution

Both backends reject malformed or unsupported parameters. In the REST
chat-completions backend, an explicit OPC UA parameter overrides the matching
field in the JSON request body. The backend preserves body fields without a
matching parameter.

The server sets `SpecificationVersion` from the source-generated
`Opc.Ua.AI.ModelVersions.Target` constant. The AI NodeSet's target model
version determines this constant, so updating the NodeSet also updates the
published version without a separately maintained literal.

## Example

The sample in
[`samples/AI/ModelManagementServer`](../samples/AI/ModelManagementServer) hosts
the node manager with `AddAI`. By default it uses the `ChatClient` path and the
sample composition root supplies a small `IChatClient` over the
OpenAI-compatible endpoint. `verify_backend.py` is a throwaway endpoint that
speaks enough of that contract for local validation. The [sample client](../samples/AI/README.md)
connects anonymously. Only opt in on an isolated test host with the necessary
Call permissions:

```powershell
python samples/AI/verify_backend.py 5273
dotnet run --project samples/AI/ModelManagementServer -- `
  --host localhost --AiModelManagement:AllowAnonymousInference=true
dotnet run --project samples/AI/ModelManagementClient
```

Set `InferenceBackend__Kind=RestChatCompletions` to select the REST backend for
an endpoint that requires direct REST access. Configure
`FallbackInferenceBackend__Kind` independently when the fallback uses a
different wire contract from the primary.

## Limitations

- The companion specification is a draft, so namespace URIs and NodeIds can
  change.
- The sample publishes a real `LearningJobType` instance and a real
  `SamplesCollected` counter. Host-level code can call the server-side
  accounting API when ground-truth corrections arrive, including empty or
  retracted observations. The sample does not simulate retraining, candidate
  generation, or promotion.
- `IChatClient` has no standard model-enumeration method, so hosts that need a
  catalogue should configure `InferenceBackendOptions.Models`.
- The libraries do not reference vendor SDKs. If your hosting application needs
  a provider package, add it there and expose it through `IChatClientFactory`.
- The AI inference and sample projects disable Native AOT because the
  `Microsoft.Extensions.AI` ecosystem uses reflection in areas this repository
  builds with warnings as errors.

## See also

- [AI sample README](../samples/AI/README.md)
- [Developer guide](DeveloperGuide.md)
- [Vision developer guide](Vision.md)
- [Robotics developer guide](Robotics.md)
