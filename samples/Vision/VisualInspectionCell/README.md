<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Visual Inspection Cell

`VisualInspectionCell` is the server half of the visual-inspection sample. It
hosts one address space containing four companion areas:

- **Vision** — `BracketFixtureCamera`, the `FixtureImages` inline PNG clip
  endpoint, and `BracketInspectionPipeline`.
- **AI Model Management** — the `visual-inspection-primary` deployment, a
  learning job, and the `Invoke` path used for model provenance.
- **ISA-95 Job Control V2** — an allowlisted inspection order and a
  rework/reject order.
- **Alarms & Conditions** — `OperatorDispositionDialog`, a
  `DialogConditionType` used when a result is not decidable.

The server is intentionally a host for companion composition, not the owner of
the production decision loop. The paired
[VisualInspectionAgent](../VisualInspectionAgent) connects as an external
orchestrator and drives the cycle with typed clients.

The cell exposes `SubmitInspectionResult` on the inspection pipeline. It
requires the existing Operator role over an encrypted channel and reconciles
only results retained by that pipeline. It keeps up to 16 reconciliation
records in acceptance order.

```mermaid
graph TD
    Server["VisualInspectionCell server"]
    Vision["Vision root"]
    Sensor["BracketFixtureCamera<br/>ImageSensorType"]
    Clip["FixtureImages<br/>inline PNG clips"]
    Pipeline["BracketInspectionPipeline<br/>InferencePipelineType"]
    AI["AI Model Management<br/>deployment + learning job"]
    Jobs["ISA-95 Job Control V2<br/>fixed order catalogue"]
    Dialog["OperatorDispositionDialog<br/>DialogConditionType"]

    Server --> Vision
    Vision --> Sensor
    Sensor --> Clip
    Vision --> Pipeline
    Pipeline -->|"Deployment"| AI
    Pipeline -->|"LearningJob"| AI
    Server --> Jobs
    Server --> Dialog
```

## Running

Prerequisites: .NET 10 SDK.

```powershell
dotnet run --project samples\Vision\VisualInspectionCell\VisualInspectionCell.csproj --framework net10.0 -- `
  --insecure --AiModelManagement:AllowAnonymousInference=true
```

The default endpoint is `opc.tcp://localhost:62865/VisualInspectionCell`.
`--host <name>` and `--port <number>` configure the endpoint host and port. The
anonymous operator role is mapped for the local sample. The paired agent uses
that role. On an isolated test host, explicitly allow it to request inference
as shown above. Certificate acceptance does not grant inference access.

`--insecure` is a demo convenience. It accepts untrusted certificates and must
not be used for production systems.

It is also, in practice, required to run the pair on a fresh machine. The flag
sets `AutoAcceptUntrustedCertificates` on the server, and without it the cell
rejects the agent's self-signed certificate with `BadCertificateUntrusted` and
the agent fails with `BadNotConnected` - which reads like a connectivity problem
rather than a trust one. Start both halves with `--insecure`, or trust the
agent's certificate in the server's PKI store first.

## Startup options

| Option | Meaning |
|---|---|
| `--host <name>` | Endpoint host name. Default `localhost`. |
| `--port <number>` | Endpoint port. Default `62865`. |
| `--inferenceLocation OnServer\|EdgeOffServer` | Selects the advertised Vision inference location. Default `OnServer`. |
| `--insecure` | Demo-only certificate convenience. |
| `--AiModelManagement:AllowAnonymousInference=true` | Allow anonymous demo inference. Off by default. |
| `--pki-root <absolute-path>` | Use a private certificate-store root instead of the hosting default. Does not enable automatic peer trust. |
| `--run-seconds <1-3600>` | Stop the hosted server after a bounded run. Omit for the normal interactive lifetime. |

For an owned, non-rendering qualification run, select a private PKI root and an
unused loopback port, without `--insecure`:

```powershell
dotnet run --project samples\Vision\VisualInspectionCell\VisualInspectionCell.csproj --framework net10.0 -- `
  --host 127.0.0.1 --port 62865 --pki-root D:\owned-vision-run\pki --run-seconds 120 `
  --AiModelManagement:AllowAnonymousInference=true
```

Establish trust explicitly in the client's and server's private peer stores
before connecting with SignAndEncrypt. The cell uses checked-in PNG fixtures and
an in-process backend; it does not need a camera, media download, renderer or GPU.

## Fixtures and measurement

The cell serves three 800 x 600 PNG fixtures from `Fixtures/` through the
Vision media provider. The camera scale is 10 px/mm, so one pixel is 0.10 mm.
That one-pixel pitch is carried as `VisionCharacteristicDataType.Uncertainty`;
it is not invented to force a result.

| Fixture | Why it exists |
|---|---|
| `bracket-ok.png` | Bore diameter is 12.00 mm, so the interval `[11.90, 12.10]` is wholly inside `[11.80, 12.20]`. |
| `bracket-not-ok.png` | Bore diameter is 12.60 mm, so the interval `[12.50, 12.70]` is wholly outside the bore tolerance. |
| `bracket-ambiguous.png` | The intended slot is 8.15 mm, but at 10 px/mm it draws as 81.5 px and can only be represented as 8.10 mm. The interval `[8.00, 8.20]` straddles the 8.15 mm upper limit. |

## What the cell publishes

- `BracketFixtureCamera` (`ImageSensorType`) with simulated reality,
  `RGB8`, 800 x 600 resolution, 10 px/mm intrinsics, and `fixture_table` as the
  frame id.
- `FixtureImages`, an inline PNG clip endpoint with endpoint URI
  `opcua-inline://visual-inspection-cell/fixtures`.
- `BracketInspectionPipeline`, bound to the camera, an AI deployment, a learning
  job, `VisualInspectionInferenceProvider`, and `VisualInspectionFeedbackSink`.
- A fixed ISA-95 V2 catalogue with `VIS-INSP-BRACKET-001` and
  `VIS-REWORK-REJECT-001`. `InspectionJobControlProvider` rejects any other job
  order id instead of accepting invented payloads.
- `OperatorDispositionDialog`, the human-disposition condition the agent uses
  when the deterministic rule returns `NotDecidable`.

The fixture clip endpoint and pipeline advertise `Ready` after their in-process
providers are attached. `GetClip` selects a fixture by its file name or a known
published ResultId; `RunInference` requires an explicit acquisition timestamp for
stable result correlation. A retained clip keeps its acquisition ID, digest, and
bounds. If the fixture bytes have changed, the cell refuses to serve them for that
acquisition. Inline reads also publish the verified acquisition in
`LatestClipEnvelope`. The sample does not implement continuous inference.

## Deliberately not implemented

The sample publishes and counts learning samples, but it does not pretend to
retrain a model or promote a candidate. That is the same line taken by the
[AI Model Management sample](../../AI/README.md): a simulated MLOps loop would
mislead readers about the part of the specification a sample cannot honestly
demonstrate.

## Related docs

- [Vision developer guide](../../../docs/Vision.md) — see *Visual inspection: a cross-companion cell*
- [Vision developer guide](../../../docs/Vision.md)
- [AI Model Management developer guide](../../../docs/AI.md)
- [ISA-95 developer guide](../../../docs/ISA95.md)
- [Alarms and Conditions](../../../docs/AlarmsAndConditions.md)
