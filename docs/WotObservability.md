<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Live WoT OTLP delivery

`Opc.Ua.WotCon.Bindings.Observability` and `Opc.Ua.WotCon.Server.Observability`
provide the delivery stage of OPC 10101-5 and OPC 10100-3. The input is an
**already mapped** OTLP JSON item, not a raw UA value or an arbitrary HTTP
request. Registration starts no export. The application selects a route for a
verified, committed publication and retains its delivery handle.

## Register and activate

Use `Microsoft.Extensions.DependencyInjection` with the regular OPC UA server
and WoT registry. Register a local implementation of `IWotOtlpPolicy`. There
is no permissive implementation or fallback to an acquisition credential.

```csharp
var endpoints = new WotEndpointPolicy();
endpoints.AllowedHosts.Add("collector.example.org");
services.AddSingleton<IWotOtlpPolicy>(exportPolicy);
builder.AddWotRegistryServer()
    .AddWotEndpointPolicy(endpoints)
    .AddWotOtlpDelivery("factory-registry");
```

`builder` is the server's `IOpcUaBuilder`. Start the generic host before
calling `Activate`. Without DI, construct `WotOtlpHost` with the same registry
identity, `IWotRegistryService`, policy, endpoint policy and optional
`TimeProvider`, call `StartAsync` and dispose it asynchronously.

```csharp
var host = servicesProvider.GetRequiredService<WotOtlpHost>();
var registry = servicesProvider.GetRequiredService<IWotRegistryService>();
var active = registry.Current.FindResource(groupId, resourceId)
    ?? throw new InvalidOperationException("Unknown TD");
var publication = new WotOtlpPublication("factory-registry", active, verifiedViewRevision);
var receiver = new WotOtlpReceiver(
    "plant", "r1", "https://collector.example.org", true, "outbound");
var binding = WotOtlpBinding.FromView(resolvedView, "telemetry", [receiver]);
await using var route = host.Activate(publication, binding);

// resource and metric are JsonElement values from the trusted mapper.
var item = new WotOtlpRecord(outputId, WotOtlpSignal.Metrics, resource, metric);
bool admitted = route.TryEnqueue(item);
// Keep the route alive while its source is active. Inspect from an operator context.
WotOtlpDiagnostics counters = route.Inspect();
```

`resolvedView` is a resolved TD in the `http://opcfoundation.org/UA/WoT-Observability/Export`
scenario. Bind `obs` to `http://opcfoundation.org/UA/WoT-Observability/` and declare
`"obs:mode": "delivery"` at the root. A nested acquisition mode does not activate delivery.
`FromView` requires one live OTLP/HTTP JSON binding with an `obs:receiver` name.
Supply the operator-approved HTTP configurations for this owner, not addresses or security
definitions from the document. Exactly one name must match, including case. The sender
rejects inline targets, mapping-only views, plans, templates, recording, replay and multiple
bindings. Each queue is in memory; restarting the host discards pending records.
The caller verifies the committed
inputs, supplies the exact view revision and checks the complete output and
route selection before activation. `FromView` reads one named declaration
using expanded IRIs or prefixes bound at the document root. It is not a plan
validator or a route selector. The delivery handle is pinned to the committed
version, digest, incarnation and projection generation. A change to a desired
version alone is not a request to switch receivers.

`Authorize` must check the registry, publication and view revision, required
fields, binding, service paths, receiver name, exact configuration revision and operator grant. It
returns a stable **export-only** `IWotCredentialProvider` scoped to that
approval and credential revision. Resolve only the configured credential reference,
the observability `OtlpHttp` binding URI and the approved effective endpoint.
The provider returns a bearer `WotCredential` with just an `Authorization`
header. Each attempt resolves it anew. Return null to revoke access. A
different provider instance requires retiring the old route and activating a
new one. `CanSend` also checks the rule, resource and actual item, including
optional attributes. Checks must be thread-safe and nonblocking. Credential
lookups must observe cancellation. Protect `CanInspect` using the calling
operator's permissions and return only sanitized receiver text from
`RedactReceiverMessage`, or null.

## Supported delivery profile

- Live OTLP/HTTP with explicit `json` encoding, HTTPS, one locally approved bearer
  scheme (header only), and `none` or `gzip` compression. Additional headers cannot set
  credentials, cookies or the request authority. A base can serve
  metrics, logs and traces; an exact endpoint serves one signal. Redirects
  and cookies are disabled. Both a nonempty WoT host allow-list and a
  route-specific grant are required. As with `WotEndpointValidator`, address
  range filters apply to literals, not DNS results.
- One item is an OTLP `Metric` containing a single gauge, sum or histogram
  point, a `LogRecord` or a `Span`. The mapper supplies identifiers, time,
  resource and attributes. Provide `service.name`, the stable operator-managed
  `service.instance.id` and `org.opcfoundation.wot.subject` on the resource.
  Repeat the exact subject on each metric point. Put `org.opcfoundation.wot.source`
  on every point, log or span with the original TD identifier and affordance pointer.
  The sender adds the WoT scope and combines
  adjacent items with identical encoded envelopes. For multiple selected
  routes, offer the same immutable item once to each handle. One owner cannot
  activate two routes to the same effective URL for the same service.
- Each route has one serial worker and independent memory limits. View
  settings apply before binding overrides. The default queue holds 2,048
  records and 16 MiB of single-item request sizes. The default request cap
  is 4 MiB before compression. `queueRecords`, `queueBytes`, `requestBytes`,
  `batchDelayMs` (1,000), `queueAgeMs` (60,000) and `timeoutMs` (10,000)
  accept positive signed 32-bit integers. `maxRetries` defaults to three
  and accepts 0 through 2,147,483,646. Only `workers: 1` is supported.
  `overflow` can discard the oldest waiting item (default) or the arrival.
  In-flight items remain charged and cannot be evicted.
- Admission and first dispatch have separate monotonic deadlines. Only
  429, 502, 503, 504 and missing acknowledgements trigger retries. The
  sender respects `Retry-After`; otherwise it doubles the delay from one
  second up to 32 seconds. A late or lost acknowledgement can produce
  duplicates. Successful responses must be OTLP JSON objects of at most
  64 KiB. A partial response accounts for a batch, not guessed point IDs.
- `Inspect()` reports the publication, effective limits, queue and flight
  usage, request attempts, acknowledgements, receiver rejections, local
  losses, unknown outcomes, per-reason totals and the latest 128 events.
  Admission sequences are local to the counting period. Unknown outcomes
  are counted within local loss. Activation starts a new period, identified
  by a GUID and UTC start time.

Disposal, host shutdown and registry retirement close admission, discard
waiting records and request cancellation of in-flight sends. Retirement
does **not** flush. A request already dispatched may reach the receiver.
No queue or counters are restored after process exit. This delivery stage
does not implement acquisition, signal mapping, automatic refresh planning,
replay, scrape serving, Protobuf, gRPC, plaintext HTTP or credential rotation
inside an active route.
