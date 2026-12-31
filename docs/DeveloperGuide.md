<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Developer Guide

This guide is the starting point for contributing to the OPC UA .NET Standard stack. It covers what to install, how to build and test, the coding standards ("dos and don'ts"), and task-oriented "how to" recipes (starting with how to add logging). It links out to the topic-specific documents in [docs/README.md](README.md) rather than repeating them.

If you are new here, read the sections in order: [Prerequisites](#prerequisites) → [Repository layout](#repository-layout) → [Building](#building) → [Running tests](#running-tests) → [Coding standards](#coding-standards-dos-and-donts). The [How-to guides](#how-to-guides) and [Packages, platform support, and versioning](#packages-platform-support-and-versioning) sections are reference material you can jump to as needed.

## Contents

- [Prerequisites](#prerequisites)
- [Repository layout](#repository-layout)
- [Building](#building)
- [Running tests](#running-tests)
  - [Testing NodeManager lifecycle components](#testing-nodemanager-lifecycle-components)
  - [Testing UaLens](#testing-ualens)
- [Coding standards (dos and don'ts)](#coding-standards-dos-and-donts)
- [How-to guides](#how-to-guides)
  - [Add a log message (source-generated)](#add-a-log-message-source-generated)
  - [Other common tasks](#other-common-tasks)
- [Packages, platform support, and versioning](#packages-platform-support-and-versioning)
  - [Released packages](#released-packages)
  - [Supported target frameworks](#supported-target-frameworks)
  - [Supported analyzer and source generator hosts](#supported-analyzer-and-source-generator-hosts)
  - [Versioning](#versioning)
- [Continuous integration](#continuous-integration)
  - [What runs where](#what-runs-where)
  - [Test tiers](#test-tiers)
  - [Running the full scope](#running-the-full-scope)
  - [Required checks and coverage](#required-checks-and-coverage)
  - [Reproducing a CI leg locally](#reproducing-a-ci-leg-locally)
  - [Pull requests from outside contributors](#pull-requests-from-outside-contributors)
  - [Azure Pipelines on other branches](#azure-pipelines-on-other-branches)
- [Contributing and pull requests](#contributing-and-pull-requests)
- [Related documentation](#related-documentation)

## Prerequisites

- **.NET SDK 11.0.100 or later (11.0 feature bands)** — `global.json` sets this minimum and selects the highest installed stable 11.0 SDK through `rollForward: latestFeature`; prerelease SDKs are excluded. (`actions/setup-dotnet` reads `latestMajor` as "the current LTS", which would install a .NET 10 SDK in CI.) CI installs the exact `global.json` SDK into a job-private directory through `.github/actions/setup-repository-dotnet`, so newer SDKs preinstalled on the runner image are not selected. The class libraries still *target* older frameworks (see [Packages, platform support, and versioning](#packages-platform-support-and-versioning)); those target frameworks do not determine the SDK used to build the repository.
- **An IDE (optional but recommended)** — Visual Studio 2026, Visual Studio Code with the C# Dev Kit, or JetBrains Rider. Everything can also be done from the command line with `dotnet`.
- **git** — to clone and to create feature branches.
- **Docker Desktop (optional)** — only needed to run the containerized reference server; see [ContainerReferenceServer.md](ContainerReferenceServer.md).

The C# language version is pinned (`LangVersion` 14) and analyzer/style rules are enforced by the build.
A newer .NET 11 SDK can introduce diagnostics that CI's SDK does not report.
To reproduce CI diagnostics, use the SDK version selected in the relevant CI job.

## Repository layout

| Path | Contents |
| --- | --- |
| `src/` | The core stack and higher-level libraries: `Opc.Ua.Types`, `Opc.Ua.Core*`, `Opc.Ua.Client`, `Opc.Ua.Server`, `Opc.Ua.Configuration`, `Opc.Ua.PubSub` (+ transports), the GDS / DI / LDS / WoT libraries, and the `Opc.Ua.Redundancy*` family. |
| `samples/` | Reference and sample apps: `ConsoleReferenceServer`, `ConsoleReferenceClient`, `Quickstarts.Servers`, the `Minimal*` / `PumpDeviceIntegrationServer` NativeAOT samples, `Redundant*`, etc. |
| `tests/` | Unit and integration test projects, mirroring the library structure, plus shared test frameworks. |
| `tools/` | Source generators, migration analyzers, the installable `Opc.Ua.Mcp` tool, and the [NodeSet2 to WoT export tool](WotExportTool.md). Each analyzer and generator has a build project and — for the source generators — a `*.Pack` project that packages it under a Roslyn-versioned analyzer folder. |
| `docs/` | This documentation set (indexed by [docs/README.md](README.md)). |
| `fuzzing/` | SharpFuzz / libFuzzer fuzz targets (see [Fuzzing.md](../fuzzing/Fuzzing.md)). |

Central build configuration lives at the repository root and is imported by every project:

- `UA.slnx` — the solution containing all projects.
- `Directory.Build.props` / `Directory.Build.targets` — global MSBuild properties and targets.
- `Directory.Packages.props` — [Central Package Management](https://learn.microsoft.com/nuget/consume-packages/central-package-management): every NuGet version is declared here.
- `roslyn.props` pins compiler APIs and runtime assemblies to supported analyzer hosts. `Directory.Build.targets` selects newer `System.Collections.Immutable` and `System.Reflection.Metadata` versions for test and profiling hosts that require them, without changing the analyzer closure.
- `common.props` / `targets.props` — shared properties, analyzer settings, and the target-framework matrix.
- `.editorconfig` — the authoritative code-style and analyzer-severity rules (enforced at build time).

## Building

From the repository root:

```bash
dotnet restore UA.slnx
dotnet build UA.slnx
```

Notes:

- **Warnings are errors.** `TreatWarningsAsErrors` and `CodeAnalysisTreatWarningsAsErrors` are enabled, so compiler (`CSxxxx`), Roslynator (`RCSxxxx`) and Microsoft Code Analysis (`CAxxxx`) warnings all fail the build. Fix them rather than suppressing them; a suppression must carry a comment explaining why and a TODO to remove it.
- **Building a single target framework.** By default the libraries multi-target the whole matrix (see [Packages, platform support, and versioning](#packages-platform-support-and-versioning)). To restrict a local build to one framework, pass `-p:CustomTargetFrameworks`, for example:

  ```bash
  dotnet build src/Opc.Ua.Core/Opc.Ua.Core.csproj -f net10.0 -p:CustomTargetFrameworks=net10.0
  ```

- **Offline / restricted networks.** `NuGetAudit` is enabled and fails the build with `NU1900` when it cannot reach the audit service. If you build offline, pass `-p:NuGetAudit=false`.
- **Native runtime output.** RID-less builds keep only native package assets compatible with the build host's SDK RID fallback chain and omit native `.pdb` files. This is enabled locally and in CI to avoid copying every platform's OpenUSD, SkiaSharp, and other native libraries into each output directory. RID-specific managed assemblies and builds/publishes with an explicit `RuntimeIdentifier` are unchanged. For portable multi-RID output (including native symbols), pass `-p:KeepAllNativeRuntimes=true`. Clean existing output directories once to remove foreign native assets left by earlier builds. The OpenUSD packages still copy host libraries flat into the output root and materialize aliases; this filtering does not remove that package-owned duplication.
- **Source generators are consumed as project references.** Projects that use the in-repo generators reference `tools/Opc.Ua.SourceGeneration[.Stack]` with `OutputItemType=Analyzer`. MSBuild only hands the compiler the generator assembly itself, so `Directory.Build.targets` adds the generator's runtime closure (its output directory, minus the Roslyn host assemblies) as `Analyzer` items — the same payload the generator NuGet packages ship under `analyzers/dotnet/<roslyn>/cs`. Without it the generators cannot resolve their dependencies and fail to initialise with `CS8784`.
- **Session services use the stack generator.** `Opc.Ua.Core` selects `StackSourceGeneratorMode=Stack` for the
  service contracts and base clients. `Opc.Ua.Client` selects `Client` for the session partials. Both use
  `ClientApiGenerator` and the standard service model. `All` combines `Stack` and `Models` only.
- **Client member extensions are opt-in.** A client library can set `ModelSourceGeneratorClientAccessorsOnly` to generate typed variable accessors and placeholder enumerators over a referenced model, without checking in generated C# or duplicating model types. See [optional client member accessors](../tools/Opc.Ua.SourceGeneration/readme.md#optional-client-member-accessors) for the inputs and configuration.
- **Analyzers and generators are shipped under a Roslyn-versioned analyzer folder.** `roslyn.props` pins the Roslyn API version, and each generator has a `*.Pack` project that ships it under `analyzers/dotnet/roslyn<major>.<minor>/cs`. See [Repository layout](#repository-layout) and the [support matrix](#supported-analyzer-and-source-generator-hosts). Because the repository's own projects consume that same build, **building this repository requires a Roslyn 5.x host** (the .NET 10 SDK or Visual Studio 2026).

## Running tests

Run the whole suite from the solution:

```bash
dotnet test UA.slnx
```

UaLens uses separate test assemblies for ordinary tests, native workflows and
application-desktop tests. See [Testing UaLens](#testing-ualens) for their commands.

Conventions and requirements:

- **Frameworks.** Test projects use either **NUnit** (with `Assert.That` assertions and **Moq** for mocking) or **TUnit** (with its own assertions and mock helpers). Do not mix the two in one project, and do not use the classic NUnit asserts (`Assert.AreEqual`, …).
- **Out-of-tree source inputs.** When `--artifacts-path` places source-backed
  fixtures outside the checkout, including repository policy,
  HTTPS listener, WoT, NodeSet comparer and model/generator tests, set
  `OPCUA_TEST_REPOSITORY_ROOT` to the checkout containing `UA.slnx`. These fixtures read their original
  repository assets there; no asset or assembly copying is needed. An invalid
  configured root fails explicitly instead of falling back to another checkout.
  Source-generator runtime probes use Server and Client outputs from the same
  artifacts directory and output pivot; build both projects with the same options.
  Reflective MCP probes likewise select the MCP server output beside the current
  test project's artifacts pivot, not another configuration or target framework.
- **NUnit 5 async assertions.** Always await `Assert.ThrowsAsync`, `Assert.CatchAsync`, and `Assert.DoesNotThrowAsync`; these methods return tasks and no longer block until the assertion completes. The enclosing test or helper must return `Task`.
- **WoT registry test storage.** File-backed registry and certificate fixtures
  create unique directories under `Path.GetTempPath()` and delete their own
  directories during cleanup. On Windows, select a short writable temporary
  root before starting the runner (for example, set `TEMP` and `TMP` to
  `D:\temp`). Registry staging keys and certificate names can otherwise exceed
  the .NET Framework path limit when appended to a long checkout directory.
  Keep repository assets in their existing locations; only writable test
  storage belongs under the temporary root.
- **Ordered NUnit fixtures.** Use `DependsOnTest` rather than the obsolete `Order` attribute. Existing sequencing-only dependencies use `AllowFailure = true` so one failed test does not suppress later tests. Filtering a dependent test also runs its prerequisites; dependency chains must not use fixture-level `Parallelizable`.
- **Coverage.** Coverage is measured with **Coverlet** and must not regress; every non-application, non-test project should stay at or above **80 %**. Two gates enforce this in CI — see [Continuous integration](#continuous-integration).
- **Integration tests.** Client/server and pub/sub features need integration tests as well as unit tests. A feature library's integration tests normally live with its unit tests in `<Component>.Tests`, for example `Opc.Ua.Robotics.Tests`, and every test project name ends in `.Tests`. Split integration tests into a separate project only when they run long, destabilise the unit tests, or the suite needs further division. Keep them deterministic: allocate a free port per fixture rather than hard-coding one, wait on the actual signal instead of using `Thread.Sleep` as a synchronisation primitive, and dispose every session, subscription and server in teardown including on failure. A flaky integration test is worse than none.
- **Hosted-server fixtures.** Keep per-test PKI roots in short, unique temporary
  directories and delete them after disposing the host. Certificate filenames
  include the application name, algorithm and thumbprint; nesting the PKI under
  a deep output path can exceed the .NET Framework path limit. When waiting for
  readiness, also observe the hosted service's execution task so startup failures
  surface immediately instead of becoming repeated readiness timeouts. Port
  retries should probe a new free port rather than choose an unchecked number.
  A fixture teardown watchdog bounds that fixture only; it must not disable
  cleanup of independent fixtures later in the same test process.
- **Allocation assertions.** Use `GC.GetAllocatedBytesForCurrentThread()` on
  every test target, including net48, and verify that the measured operations
  stay on that thread. AppDomain-wide counters include unrelated server activity
  and cannot establish the allocation cost of one operation.
- **OPC UA null values.** Assert `.IsNull` for structs implementing `INullable`,
  rather than relying on NUnit's generic `Is.Default` constraint.
- **Test output.** Keep successful-test output compact. NUnit and the test runner retain captured output and create additional copies when forwarding and serializing it to TRX; repeated exhaustive dumps can consume gigabytes of memory, inflate results artifacts, and stall the runner's shared socket (issue #4213). For small failure-only diagnostics, buffer the dump and emit it only when the test does not pass; see `EncoderCommon.TestOutput` in [`tests/Opc.Ua.Core.TestFramework/EncoderCommon.cs`](../tests/Opc.Ua.Core.TestFramework/EncoderCommon.cs). Stream large dumps to files and register them with `TestContext.AddTestAttachment` instead of building a large string or writing every line to `TestContext.Out`. `CommonTestWorkers.BrowseFullAddressSpaceWorkerAsync(..., outputResult: true)` follows this pattern: the full listing is a test-result attachment, while inline output contains only the reference count. Keep attachment files until the runner has collected them.
- **Certificate leak diagnostics.** Set `OPCUA_CERTIFICATE_LEAK_TRACKING=1` before starting a
  test process to capture allocation stacks for `Certificate` handles that are not explicitly
  disposed. The assembly-level leak detector includes live and unreachable outstanding handles,
  their allocation stacks, and the NUnit fixture where available. Tracking is enabled by default
  in Debug builds and opt-in in Release because stack capture adds per-certificate overhead. The
  equivalent AppContext switch is `Opc.Ua.Security.Certificates.CertificateLeakTracking`; set it
  before the first `Certificate` is created. A leak fails the assembly's `[OneTimeTearDown]`,
  which fails the CI run. For example, in PowerShell:

  ```powershell
  $env:OPCUA_CERTIFICATE_LEAK_TRACKING = '1'
  dotnet test `
      tests\Opc.Ua.Sessions.Tests\Opc.Ua.Sessions.Tests.csproj `
      -f net10.0 `
      -p:CustomTestTarget=net10.0
  ```
- **Before opening a pull request that changes C# source files**, the `UA.slnx` suite should pass on at least **.NET Framework 4.8** and **.NET 10.0**. An explicit waiver allows opening the pull request before those runs pass. Note which runs did not pass or were not run in the pull request. Pull requests changing only non-C# files do not need these .NET test runs.
- **Testing a specific target framework.** The libraries multi-target, but the test executables run on one framework at a time. To run the suite against a non-default framework, set `CustomTestTarget` (supported values: `net48`, `net10.0`, `net11.0`). The batch file [`tests/customtest.bat`](../tests/customtest.bat) cleans, restores, and runs the tests for a chosen target; in Visual Studio, uncomment and set the `CustomTestTarget` property in [`targets.props`](../targets.props). A clean build for the target is recommended when switching.
- **CI matrix.** The pull-request gate runs the test suite on **net48** and **net11.0**, and compiles the solution for *every* supported target framework; the remaining test matrices (net10.0 and Debug) run in scheduled or manual CI. Fix all failing, flaky, and CodeQL findings in the pipelines. See [Continuous integration](#continuous-integration).

Wire compatibility with the released 1.5 stack is covered by
[`tests/Opc.Ua.Interop.Tests`](../tests/Opc.Ua.Interop.Tests), in both
directions (current client to 1.5 server and 1.5 client to current server):

- sessions over None, the RSA policies and the ECC policies, with anonymous and
  user name logon, and the read, write, browse, call and subscription services;
- the existing `ClientTest` workers that do not depend on the in-process
  server, run against the 1.5 Quickstarts reference server
  (`ClientTestFramework.ExternalServerUrl`);
- custom data types (structures, unions, optional fields, enumerations) loaded,
  decoded and written back with the other side's complex type system;
- certificate trust with auto-accept off: untrusted peers, CA-issued
  certificates, revoked certificates;
- message sizes and service limits: multi-chunk messages, values above the
  peer's encoding limits, responses above the client's MaxMessageSize,
  operation limits, browse continuation points and security token renewal;
- events and alarms: event subscriptions with select and where clauses,
  ConditionRefresh and acknowledging an alarm of the reference server;
- subscription features: absolute and percent deadbands, queue overflow with
  DiscardOldest, triggering, Republish and TransferSubscriptions;
- identities and services: wrong passwords, X509 user tokens, RegisterNodes,
  HistoryRead, AddNodes/DeleteNodes, IndexRange, FindServers and reactivating
  a session on a new secure channel (`ServerFeatureInteropTests` and the
  feature checks of `LegacyClientInteropTests`).

The 1.5 side is
[`tests/Opc.Ua.Interop.LegacyPeer`](../tests/Opc.Ua.Interop.LegacyPeer), a
console application built from the `OPCFoundation.NetStandard.Opc.Ua.*` NuGet
packages and started as a child process, because the two stacks share assembly
names and cannot be loaded into one process. It deliberately does not import the
repository build settings. In server mode it hosts either a small interop server
with deliberately tight limits or the 1.5 Quickstarts reference server; in client
mode it runs named checks and prints one JSON result line per check, which the
tests report as separate results. The test project builds it and copies it to
`legacy-peer/` next to the tests; pass `-p:LegacyStackVersion=<version>` to test
another 1.5 release, or set `OPCUA_INTEROP_LEGACY_PEER` to the path of a
prebuilt `Opc.Ua.Interop.LegacyPeer.dll`. 1.5.378 cannot reload a certificate it
has just created in a long store path, so the tests keep their PKI folders
directly below the temp folder. The project is a `*.Tests.csproj`, so CI runs it
on every pull-request test leg like any other test project.

The same `LegacyServerInteropTests`, `LegacyClientInteropTests`,
`ServerFeatureInteropTests` and `EccInteropTests` also run against peers built
on other OPC UA stacks, in
[`tests/Opc.Ua.Interop.Peers`](../tests/Opc.Ua.Interop.Peers): `node-opcua`
(Node.js), `milo` (Eclipse Milo, Java), `asyncua` (Python), `open62541` (C),
`async-opcua` (Rust) and `gopcua` (Go, client only). The
[peer README](../tests/Opc.Ua.Interop.Peers/README.md) describes how to install
the toolchains, build each peer and run the fixtures against it. A peer speaks the same command line and
output protocol as the 1.5 peer: `server` prints `PEER-INFO {json}` (stack,
version, application URI, software version and, optionally, `policies`: the
security policy URIs the peer implements; `EccInteropTests` runs the policies
beyond the four 1.5 ECC policies, e.g. `ECC_nistP256_AesGcm`, only against a
peer that declares them) and then the ready line; `client`
prints one `RESULT {json}` line per check. Select a peer with three variables:

| Variable | node-opcua | Milo | asyncua | open62541, async-opcua, gopcua |
| --- | --- | --- | --- | --- |
| `OPCUA_INTEROP_PEER_HOST` | path of `node` | path of `java` | path of `python` | (unset) |
| `OPCUA_INTEROP_PEER_HOST_ARGUMENTS` | (unset) | `-jar` | (unset) | (unset) |
| `OPCUA_INTEROP_LEGACY_PEER` | `.../node-opcua/peer.mjs` | `.../milo/target/milo-peer.jar` | `.../asyncua/peer.py` | path of the executable |

Known defects of a stack are listed in the peer's `expected-differences.json`,
keyed by check name or `Fixture.Test`; a listed failure is reported as
inconclusive with its reason, a listed test that passes as a warning. The
[`Foreign stack interop`](../.github/workflows/interop-foreign.yml) workflow
runs every peer on Windows, Linux and macOS (open62541 on Linux only) nightly, on demand and for pull
requests labelled `interop`; it is not a required check.

Channel recovery regressions use `ManagedSessionReconnectTests` in the client
test project and `ClientChannelManagerManagedTests` / `ReconnectDeadlineTests`
in the core test project. The composed fixture scripts an in-process transport
while retaining the real session, V2 publishing workers and channel ready gate.
Use phase signals and the injected clock rather than a server-process kill or
sleeps. Keep every phase wait bounded. When checking the recreate/drain wiring,
disable the managed-session channel deadline so outer takeover cannot mask a
broken drain, and verify the parked Publish attempt has unwound before allowing
replacement-session creation to finish.

### Testing NodeManager lifecycle components

Lifecycle tests are in `tests\Opc.Ua.Server.Tests\NodeManager`, under the
`Opc.Ua.Server.Tests.NodeManager` namespace. Choose a fixture by the behavior
you need to exercise:

| Fixture | Scope |
| --- | --- |
| `ChangePreparerTests` | Private metadata and candidate ownership |
| `PreparedNodeManagerTests` | Candidate identity, disposal and retained snapshots |
| `LifecycleWriterTests` | Mutation ownership, publication sessions and shutdown drain |
| `NodeManagerRoutingTableTests` | Routing images, reservations and candidate publication |
| `ConformanceRoutingTests` | Visible conformance contributions and routed facade identity |
| `NodeManagerGenerationTests` | Slot identity, ownership, admission, quiescence and deferred-event delivery |
| `StripedCounterTests` | Entries across all stripes and cross-thread exits |
| `GenerationGateTests` | Generation admission, retirement drain and view-epoch lifetimes |
| `NodeManagerRegistrationTests` | Registration metadata and namespace copying |
| `NodeManagerLifecycleCompatibilityTests` | Primary-contract preparation, argument guards, prepared-owner cleanup, and retirement status |
| `NodeManagerCleanupAuthorityTests` | Cleanup-recovery authority binding and adapter identity |
| `NodeManagerCleanupRecoveryTests` | Participant snapshots and sanitized failure descriptions |
| `NodeManagerCleanupResourceTests` | Exact synchronous and asynchronous verification resources |
| `NodeManagerHistoryReadScopeTests` | Captured history-read scope and continuation ownership |
| `HistoryReadContinuationDispatchTests` | History continuation dispatch and generation admission |
| `GenerationReclaimerTests` | Physical retirement, cleanup retries and generation ownership |
| `GenerationReconcilerTests` | Session binding, reconciliation retries and result ownership |
| `NodeManagerCallbackPermitTests` | Callback capabilities, execution-context revocation and borrowed-admission drain |
| `NodeManagerReadinessScopeTests` | Initializer authority and captured-context revocation |
| `NodeLookupReadinessRegressionTests` | Readiness-scoped lookup and pinned request routes |
| `NodeManagerLegacyLookupScopeTests` | Pinned and expired routing views in legacy lookups |
| `NodeManagerModelChangeScopeTests` | Nested NodeVersion bumps, reentrant writes and scope restoration |
| `NodeManagerLifecycleBatchConflictTests` | Shared type-image conflicts and candidate historian binding cleanup |
| `NodeManagerLifecycleChangeSetCleanupTests` | Failed and stale commits, candidate disposal and actual writer drain |
| `NodeManagerLifecycleTests` | Hosted publication, concurrent candidate claims and startup behavior |

Every listed fixture except `NodeManagerLifecycleTests` runs without starting a
server. The conflict and cleanup fixtures use the real lifecycle and master
routing publisher over constructed server internals. Use `NodeManagerLifecycleTests`
when the behavior needs hosted requests, runtime consumers or server startup.

The macOS and net48 CI profiles keep this hosted fixture nonparallel and split
its methods into disjoint workloads: `Prepared*` first, remaining names starting
with `A` through `N`, then all remaining names. The matrix generator owns these
filters; update `CiMatrixScriptTests` and verify the discovered case multiset
when changing them. Sharding does not relax the per-project timeout or remove
cases from coverage collection.

To run the component selection:

```powershell
$fixtures = @(
    'ChangePreparerTests'
    'PreparedNodeManagerTests'
    'LifecycleWriterTests'
    'NodeManagerRoutingTableTests'
    'ConformanceRoutingTests'
    'NodeManagerGenerationTests'
    'StripedCounterTests'
    'GenerationGateTests'
    'NodeManagerRegistrationTests'
    'NodeManagerLifecycleCompatibilityTests'
    'NodeManagerCleanupAuthorityTests'
    'NodeManagerCleanupRecoveryTests'
    'NodeManagerCleanupResourceTests'
    'NodeManagerHistoryReadScopeTests'
    'HistoryReadContinuationDispatchTests'
    'GenerationReclaimerTests'
    'GenerationReconcilerTests'
    'NodeManagerCallbackPermitTests'
    'NodeManagerReadinessScopeTests'
    'NodeLookupReadinessRegressionTests'
    'NodeManagerLegacyLookupScopeTests'
    'NodeManagerModelChangeScopeTests'
    'NodeManagerLifecycleBatchConflictTests'
    'NodeManagerLifecycleChangeSetCleanupTests'
)
$filter = ($fixtures | ForEach-Object { "FullyQualifiedName~Opc.Ua.Server.Tests.NodeManager.$_" }) -join '|'
dotnet test tests\Opc.Ua.Server.Tests\Opc.Ua.Server.Tests.csproj -f net10.0 -p:CustomTestTarget=net10.0 --filter $filter
dotnet test tests\Opc.Ua.Server.Tests\Opc.Ua.Server.Tests.csproj -f net48 -p:CustomTestTarget=net48 --filter $filter
```

Use fully qualified fixture or method names to select a narrower regression.
The `Server` and `NodeManagerLifecycle` categories select some component and
hosted tests, but not every component fixture has those categories. Use the
fixture selection above when all listed components are needed. Check the
selected and executed case names before accepting a filtered run.

`NodeManagerLifecycleTests` creates a unique fixture PKI below the process
temporary directory and deletes it during fixture teardown. For `net48` on
Windows, use a short temporary root so certificate filenames remain within
the legacy path limit:

```powershell
$env:TEMP = 'D:\temp'
$env:TMP = $env:TEMP
dotnet test tests\Opc.Ua.Server.Tests\Opc.Ua.Server.Tests.csproj -f net48 `
    -p:CustomTestTarget=net48 `
    --filter 'FullyQualifiedName~Opc.Ua.Server.Tests.NodeManager.NodeManagerLifecycleTests'
```

Keep NUnit's default work directory when running the full solution; other
fixtures load copied test assets relative to that directory. The lifecycle
PKI root does not depend on it.

`NodeManagerLifecycleChangeSetCleanupTests` binds the lifecycle's server
dependencies at construction and captures its actual writer through the
internal constructor factory. It does not set private fields or rebind a live host.
The factory must pass the lifecycle's cleanup-completion policy to the writer.
Keep the exact active-operation counts and inspect the writer's shutdown-drain
signal before disposing the caller's prepared unit; caller disposal could
otherwise conceal an admission leak. Do not inspect private writer fields or
replace the running server's master manager.

Queued-notification retention controls hold a source-validation callback through
the ownership assertion. Once that callback is released, the consumer may finish
and allow retirement before the test resumes. Observe the next queued callback
and release it after the assertion; an earlier release signal does not establish
that queued work remains pending.

### Testing UaLens

All four assemblies are registered in `UA.slnx` and use the normal NUnit runner:

| Project | Scope |
| --- | --- |
| `tests/Opc.Ua.Lens.Tests` | Protocol, model, offline and unit tests; no desktop application |
| `tests/Opc.Ua.Lens.Workflow.Tests` | Native-window workflows with injected protocol clients and an owned dispatcher |
| `tests/Opc.Ua.Lens.Desktop.Tests` | Application resources, shell/dialog regressions, NodeSet and namespace UI |
| `tests/Opc.Ua.Lens.Artifacts.Tests` | Offline artifact-validator tests and explicitly selected published/installed executable checks |

Run from the repository root with an interactive Windows desktop. Linux native
tests require X11 or `xvfb-run`; the shared CI runner supplies Xvfb. Cocoa requires
the process main thread, so these dispatcher-thread native assemblies are
Windows/Linux-only. Their source still builds on macOS.

```powershell
$env:CustomTestTarget = 'net10.0'
dotnet test tests\Opc.Ua.Lens.Tests\Opc.Ua.Lens.Tests.csproj -c Release -f net10.0
dotnet test tests\Opc.Ua.Lens.Workflow.Tests\Opc.Ua.Lens.Workflow.Tests.csproj -c Release -f net10.0
dotnet test tests\Opc.Ua.Lens.Desktop.Tests\Opc.Ua.Lens.Desktop.Tests.csproj -c Release -f net10.0
dotnet test tests\Opc.Ua.Lens.Artifacts.Tests\Opc.Ua.Lens.Artifacts.Tests.csproj -c Release -f net10.0
```

The assemblies isolate native dispatcher lifetimes without category-dependent
multi-pass handling in the shared runner. Collect coverage with the normal
`tests/coverlet.runsettings.xml`; results from all applicable assemblies contribute
to the unchanged coverage gate.

The `[Explicit]` repository-sample probes run owned, finite servers with private
PKI. Select each probe by its unique name rather than combining its filter with
ordinary tests, which can leave explicit cases unexecuted. The identity probe
qualifies forward/reverse authentication and key replacement; the continuity
probe checks real transfer/recreation and revised settings; the DI probe uses
the existing nonphysical software-update sample plus controlled preparation.
Check the executed count and the TRX, not merely a successful build. For example:

```powershell
$case = 'PrivateAuthenticatedIdentitiesSurviveEngineReplacementWithoutAnonymousFallbackAsync'
dotnet test tests\Opc.Ua.Lens.Tests\Opc.Ua.Lens.Tests.csproj -c Release -f net10.0 `
    -p:CustomTestTarget=net10.0 --filter "FullyQualifiedName~$case"
```

The DI sample project is referenced under an assembly alias because it generates
its own Pumps model; do not expose those duplicate types through the global alias.
These managed probes do not replace the published NativeAOT/RID checks.

For actual graceful persistence, select
`PrivateDurableContinuityRestoresAcrossGracefulOwnedProcessRestartAsync`. It starts
the real reference server in two successive owned child processes, retaining only
that run's private working directory and PKI between them. It checks transfer,
revised settings, resumed values and automatic recovery of the borrowed primary
session, then removes the private store after both processes exit.
`OwnedServerStartupFaultDoesNotWaitForReadiness` separately checks failed startup
after control-pipe admission; startup readiness must not hide a failed hosted task.

`PrivateConfiguredColdFailoverReportsRecreationAndRetainedSourceWithoutDisposingPrimaryAsync`
uses two distinct private-PKI servers and the existing redundancy metadata and
target-selection providers. Its cold peer has no mirrored subscription state:
recreation and uncertain source cleanup are explicit expected outcomes, not
evidence of hot/mirrored queue recovery.

The [desktop test assembly](../tools/Opc.Ua.Lens/DesktopTesting.md) runs its full
NUnit-discovered suite, including pending-write shutdown, dialog cancellation,
keyboard navigation, inspector publication, minimum-size, NodeSet and namespace
checks. The external-file responsiveness probe remains `[Explicit]`.
Native publishing and managed-tool
installation are [separate artifact checks](../tools/Opc.Ua.Lens/README.md#publish-and-package).
Managed packaging produces one selector and three RID-specific payloads;
the artifact workflow installs the same package set on Windows, Linux and macOS.
The signing workflow builds those managed RID outputs before signing so the
subsequent `pack --no-build` does not recompile signed assemblies.
Both artifact forms also run a separate opt-in native viewport check through the
application's main-thread desktop lifetime, including Cocoa/Metal. It retains two
validated PNGs around a live stage update and requires native allocations to drain;
ordinary startup success alone is not native rendering acceptance. The runner's
negative acceptance cases run as ordinary NUnit tests in
`Opc.Ua.Lens.Artifacts.Tests`, without a desktop or renderer. Its `[Explicit]`
`PublishedArtifactTests` fixture launches the selected executable in a separate
process; the test project does not reference the application. Tests retain TRX,
stdout/stderr, image digests and timeout/exit evidence. A failed native check
remains a failure; no debugger replay supplies acceptance.

Artifact builds use the public nuget.org dependency versions pinned in
`Directory.Packages.props` and the checked-in `NuGet.config`. Installation checks
use only the UaLens packages built by that workflow, not an older published tool.
Native smoke deadline failures report the compositor status and retained-frame
counters. The viewport keeps its bounded presentation loop active after a
successful frame so queued camera captures and live stage edits also render on
backends that otherwise return a one-shot presentation result.
Required backend probe exceptions are also reported to the viewport owner
immediately; cancellation remains cancellation rather than a device failure.
Linux native artifact checks explicitly pass `--x11-vulkan` to select Avalonia's
Vulkan compositor. OpenUSD 0.18.0-alpha prefers shared GPU surfaces, but can present
completed Vulkan frames through host-memory readback when the compositor lacks
external-image or semaphore import support. Ordinary application defaults remain
unchanged. The separate `--allow-software-gl` opt-in permits Mesa llvmpipe for
OpenGL diagnosis. Both presentation paths retain the pixel-change and
allocation-drain checks; software-driver results are not physical-GPU qualification.

Theme checks require 4.5:1 source-text contrast and 3:1 chart-series contrast on
their defined surfaces. The native lane attaches bounded PNG captures and CSV
color-vision diagnostics to its TRX. Captures use the rendered client visual;
they do not qualify an OS compositor, physical display, screen reader or human
color perception. DPI, physical keyboard and assistive-technology acceptance
remain separate checks. Historical execution reports belong in
[the review backlog](../plans/UaLensReview.md), not the user guide.

## Coding standards (dos and don'ts)

All rules apply to new code and to existing code you touch. The `.editorconfig` is authoritative and enforced at build time; the highlights below are the ones most often missed.

**Formatting and style**

- Add the SPDX license header (`SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL` and `SPDX-License-Identifier: MIT`, as `//` comments) to every new source file.
- 4-space indentation, max line length 120, CRLF line endings, UTF-8, final newline, no trailing whitespace.
- Allman braces; always specify access modifiers explicitly; member order is constructors → properties/events → methods → fields, each `public` → `protected` → `internal` → `private`.
- Do **not** use `#region`/`#endregion` or comment-only section dividers. Nullable reference types are enabled for every project in `common.props`: do **not** add `<Nullable>` to a project or `#nullable enable` to a file (only `<auto-generated>` files need the directive).
- Put every XML-doc `<summary>` text on its own line (never a single-line `/// <summary> … </summary>`).
- Follow standard C# naming; no underscores in method or test-method names (tests use PascalCase).

**API and language**

- **Async only.** New code uses `async`/`await` (TAP). Do not add APM or sync-over-async (`.Result`, `.Wait()`, `GetAwaiter().GetResult()`) unless explicitly requested.
- **No `object` in public API** (except when overriding `Equals`). For OPC UA values use `Variant`.
- **`INullable` types** must not be wrapped in `System.Nullable<T>` (`T?`); use `.IsNull` / `.Null` instead. On struct types prefer `TryGet`/`TryGetValue` over casting; never use `Variant.AsBoxedValue` or `IUnion.Value`.
- Prefer `ArrayOf<T>` over read-only collection types / `IReadOnlyList<T>` / arrays in new public API; prefer `ByteString` over `byte[]`; prefer `Span<byte>`/`ReadOnlySpan<byte>` over `byte[]`.
- Do not use `[Obsolete]` API (outside test code) and do not add API that is not NativeAOT-compatible.
- Maintain compatibility with 2.0 (`master20`): mark replaced API `[Obsolete]` rather than removing it. API already `[Obsolete]` in a released 2.0.x version may be removed on `master`. Describe each change or removal in the [Migration Guide](MigrationGuide.md) (the 2.0 to 2.1 guide); 1.5.378 to 2.0 notes belong in [`migrate/2.0.x/`](migrate/2.0.x/README.md) and on `master20`.

**Concurrency**

- Never expose locks in any API surface. For a synchronous lock use `System.Threading.Lock` (a polyfill is provided for older TFMs) — never `private readonly object m_lock = new()`. Prefer `SemaphoreSlim` where async coordination is needed.

**Architecture**

- Make non-abstract public classes `sealed` by default; prefer a provider model with injectable providers over inheritance.
- Wire new functionality into the dependency-injection infrastructure (with a direct "construct it yourself" fallback) and expose it through the fluent API where possible.
- Reuse the existing base services (telemetry, file system, certificate/secret stores, state machines, sessions, source generators, …) instead of re-implementing them.

**Security**

- Never hardcode credentials, certificates, or secrets. Manage certificates through the certificate store system and secrets through the secret store (see [CertificateManager.md](CertificateManager.md) and [Certificates.md](Certificates.md)).
- Use only SHA-2 or stronger hash algorithms; use the audit and redaction APIs for sensitive data.

**Logging** — use source-generated logging; never call `ILogger.LogInformation/LogError/…` directly. See [Add a log message (source-generated)](#add-a-log-message-source-generated).

## How-to guides

### Add a log message (source-generated)

The stack uses [`LoggerMessageAttribute`](https://learn.microsoft.com/dotnet/core/extensions/logger-message-generator) source-generated logging **everywhere**. It avoids boxing value-type arguments, caches the message formatter, and emits an `IsEnabled` check so a disabled level costs nothing. Direct `ILogger.LogInformation/LogError/…` calls are not allowed. The runtime/observability side (how the `ILogger` is created from `ITelemetryContext`) is documented in [Diagnostics.md](Diagnostics.md#high-speed-logging-and-source-generators); this section is the authoring recipe.

**Recipe**

1. **Get a logger.** Obtain an `ILogger` from the ambient `ITelemetryContext` (`telemetry.CreateLogger<T>()`); most types already hold one in an `m_logger` field.
2. **Find or create the log class.** Each file that logs has, at its end, an `internal static partial class <PrimaryClass>Log` holding `[LoggerMessage]` **extension methods on `ILogger`**. Add your message there. If several closely-related files emit the *same* messages, use one shared `<Area>Log` class instead of duplicating (for example the encoders/decoders in `Opc.Ua.Types` share `EncodingLog`).
3. **Reserve an event id.** Each project has one `internal static class <AssemblyToken>EventIds` at its root (see [Event-id convention](#event-id-convention)). Use the existing per-class offset.
4. **Declare the message.** Add a partial method with `[LoggerMessage(EventId = <AssemblyToken>EventIds.<Class> + <index>, Level = LogLevel.<Level>, Message = "…")]` (see [Log class convention](#log-class-convention)).
5. **Call it.** Replace the old `logger.LogXxx(...)` call with `logger.<MethodName>(args)`.

#### Event-id convention

Each project owns exactly one event-id class, named `<AssemblyToken>EventIds`, in `namespace Opc.Ua`, in a file `EventIds.cs` at the project root. `<AssemblyToken>` is the assembly name with the `Opc.Ua.` prefix removed and dots dropped — for example `Opc.Ua.Core` → `CoreEventIds`, `Opc.Ua.Core.Types` → `CoreTypesEventIds`, `Opc.Ua.Client` → `ClientEventIds`.

The token prefix is required because the stack uses `InternalsVisibleTo`: two `internal` classes with the same name in the same namespace collide across an IVT boundary (`CS0436`). The class holds one `public const int` offset per log class. Offsets are assigned in class-alphabetical order starting at 0; each block reserves at least five spare slots for future messages and is then rounded up to the next multiple of ten, so ids stay documented and managed in one place. Every log method sets `EventId = <AssemblyToken>EventIds.<Class> + <zero-based message index within that class>`.

If adding a message would leave fewer than five spare IDs in an existing block, preserve the
published IDs. Append a new `<Class>Continued` offset for the same log class, starting at index
zero within the new block. Allocate new blocks alphabetically within the change. For example,
`SubscriptionManagerContinued` extends `SubscriptionManager` without renumbering later classes.

##### Narrow exception: retained EventSource-compatibility ids

The four legacy `System.Diagnostics.Tracing.EventSource` providers (`OPC-UA-Core`, `OPC-UA-Client`, `OPC-UA-Server`, `Opc.Ua.ChannelManager`) were removed and replaced with `[LoggerMessage]` equivalents. Their compatibility log methods are a deliberate, narrow exception to the convention above: each keeps the exact numeric id, event name, level, message template, and structured fields the corresponding ETW event had, so consumers can preserve event identity when they migrate from ETW to `ILogger`. Concretely:

- The compatibility log class uses the **old provider name as its `ILogger` category** (e.g. `"OPC-UA-Core"`, `"Opc.Ua.ChannelManager"`) instead of the typed, per-class category used elsewhere in the project.
- `EventId` resolves to the **literal legacy numeric id** (e.g. `10` for `OPC-UA-Core`'s former `ServiceCallStart`) rather than a normal per-class offset. Keep these values in the affected project's `EventIds.cs`; compatibility ids are scoped to their own logger category, so they may intentionally overlap ordinary per-assembly values.
- Every compatibility method sets `EventName` explicitly (`[LoggerMessage(EventId = 10, EventName = "ServiceCallStart", Level = LogLevel.Trace, Message = "...")]`) so `EventId.Name` matches the original ETW event name exactly.
- ETW-only metadata (provider GUID, `Task`, `Keywords`, manifest) is **not** retained because there is no `ILogger` equivalent.
- Do **not** use this pattern for new log messages. It exists only to preserve the event identities that previously shipped through the four EventSource providers; see [Diagnostics.md](Diagnostics.md#high-speed-logging-and-source-generators) and [migrate/2.0.x/telemetry.md](migrate/2.0.x/telemetry.md) for the full removal/compatibility mapping.

#### Log class convention

- **One log class per file**, named `<PrimaryClass>Log`, `internal static partial`, appended at the end of the file inside the same namespace.
- Methods are **extension methods on `ILogger`** (`public static partial void <Name>(this ILogger logger, …)`) so call sites read naturally as `logger.<Name>(…)`.
- Identical `this ILogger` overloads (same name and parameter types) declared in more than one class of the same namespace collide (`CS0121`) — deduplicate them into a single shared `<Area>Log` class. Overloads that differ by name or by parameter type are fine.

#### Message, level, and parameter rules

- **Message text** is exact and static; use named placeholders (`{ChannelId}`) that match a parameter of the same name. Never interpolate (`$"…"`). An `Exception` argument is detected by its type and does not need a placeholder.
- **Parameter types** must match the real argument type. Do **not** use `object`/`object?`, and do **not** call `.ToString()` on an argument (type the parameter instead, e.g. an enum or `int`); an unnecessary `.ToString()` trips `RCS1097`/`CA1305`. Declare a parameter nullable (`string?`, `Uri?`, `Exception?`) only when the argument can actually be null, otherwise the compiler reports `CS8604`.
- **Classify sensitive parameters.** A parameter that holds a network address (URL, host, IP address, `EndPoint`, port), an application identity (certificate, subject, thumbprint, application URI), a user identity, a file or store path, or free text that can contain them (an exception message) carries the matching `Opc.Ua.Redaction` attribute, e.g. `[NetworkAddress] Uri? endpointUrl`. Ids used for correlation (`ChannelId`, `SessionId`) stay unclassified. A `System.Net.EndPoint` parameter needs `#pragma warning disable LOGGEN036` around its declaration. See [Diagnostics.md](Diagnostics.md#sensitive-data-in-logs-data-classification).
- **Guard only expensive arguments.** If a call passes an expensive computed argument (`string.Join(...)`, a LINQ projection, `.ToString()` on a complex object) wrap it in `if (logger.IsEnabled(<level>))`; source generation does not suppress eager evaluation of the *arguments*, and `CA1873` flags it. Do **not** guard cheap arguments (locals, fields, ids) — over-guarding trips `RCS1006`/`RCS1061`. A guard must never gate an expression that has an observable side effect.
- **Dynamic levels stay hand-written.** `[LoggerMessage]` needs a compile-time `Level`. A call whose level is only known at runtime keeps the structured `logger.Log(logLevel, "{Template}", args)` form wrapped in `if (logger.IsEnabled(logLevel))`. These are the only remaining direct `ILogger.Log` calls.
- **Shared/linked source files** that are `<Compile Include>`-d into more than one project (for example a sample file linked into a test project) cannot reference another assembly's `<AssemblyToken>EventIds` class — give their log class literal `EventId` integers in a high, dedicated range instead.
- **Duplicate generator on netstandard.** A project that also references an R9 package (`Microsoft.Extensions.Http.Resilience`, `.Compliance`, `.Telemetry`, …) gets the `Microsoft.Gen.Logging` generator in addition to the in-box one; on `netstandard` both implement every partial method (`CS0757`). The repo's `Directory.Build.targets` removes the R9 analyzer on `netstandard` only — no per-project action is needed.

**Worked example**

```csharp
// EventIds.cs (project root) — the assembly-token prefix avoids CS0436 across
// InternalsVisibleTo boundaries.
namespace Opc.Ua
{
    internal static class TypesEventIds
    {
        public const int Encoding = 20;   // shared codec block (reserves 20)
        public const int Matrix = 50;     // per-file block (reserves 10)
    }
}

// end of Matrix.cs
internal static partial class MatrixLog
{
    [LoggerMessage(EventId = TypesEventIds.Matrix + 0, Level = LogLevel.Debug,
        Message = "ReadArray read dimensions[{Index}] = {Dimensions}. Matrix will have 0 elements.")]
    public static partial void ReadArrayZeroDimension(this ILogger logger, int index, int[] dimensions);
}

// call site
logger.ReadArrayZeroDimension(index, dimensions);
```

**Checklist**

- [ ] Message text and level are unchanged from the original call (behavior-preserving).
- [ ] Placeholders are named and match parameter names; no interpolation.
- [ ] Parameter types match the arguments; nullable only where needed; no `object`.
- [ ] Sensitive parameters carry an `Opc.Ua.Redaction` classification attribute.
- [ ] Expensive arguments are guarded with `IsEnabled`; cheap ones are not.
- [ ] `EventId` uses the project's `<AssemblyToken>EventIds` offset (or a literal range for a shared/linked file, or a literal legacy id with an explicit `EventName` for a retained EventSource-compatibility message — see [the narrow exception](#narrow-exception-retained-eventsource-compatibility-ids)).
- [ ] When testing with a mocked `ILogger`, stub `IsEnabled(...) => true` and match on `EventId.Name`, not the (empty) source-generated state `ToString()`.

### Other common tasks

- **Add a new feature** — implement it in the right library, add unit and (for client/server/pubsub) integration tests, update or add a doc under `docs/`, and keep backward compatibility (see [Coding standards](#coding-standards-dos-and-donts)).
- **Add a document** — put it in `docs/` and link it from [docs/README.md](README.md).
  Describe the repository's current interfaces and behavior, not the implementation
  history or whether a feature was already present. Version-to-version changes
  belong in the migration guides and changelogs.
- **Add a dependency** — declare the version in `Directory.Packages.props` (Central Package Management), prefer AOT/trimmable and permissively licensed packages, and get maintainer approval first.
- **Certificates and secrets** — see [Certificates.md](Certificates.md) and [CertificateManager.md](CertificateManager.md).
- **Source-generated node managers / data types** — see [NodeManagers.md](NodeManagers.md#source-generated-node-managers) and [SourceGeneratedDataTypes.md](SourceGeneratedDataTypes.md).
- **Server namespace metadata / history advertisement** — see [NodeManagers.md](NodeManagers.md#server-address-space-metadata).
- **Dependency injection** — see [DependencyInjection.md](DependencyInjection.md).
- **NativeAOT** — see [NativeAoT.md](NativeAoT.md).

## Packages, platform support, and versioning

### Released packages

The following NuGet packages are released on a monthly cadence (with hot fixes for security issues). The `OPCFoundation` prefix is reserved, and the assemblies and packages are signed by the OPC Foundation.

- [OPCFoundation.NetStandard.Opc.Ua](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua/) — a convenience meta-package that bundles a default set of stack packages; see its [package inventory](../nuget/MetaPackageREADME.md#what-you-get). Reference PubSub and other optional feature packages separately. Prefer referencing individual packages to reduce your dependency surface.
- [OPCFoundation.NetStandard.Opc.Ua.Types](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.Types/)
- [OPCFoundation.NetStandard.Opc.Ua.Core.Types](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.Core.Types/) — the generated OPC UA NodeSet models and state classes.
- [OPCFoundation.NetStandard.Opc.Ua.Core](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.Core/) and [OPCFoundation.NetStandard.Opc.Ua.Security.Certificates](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.Security.Certificates/) — required by both client and server projects.
- [OPCFoundation.NetStandard.Opc.Ua.Configuration](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.Configuration/) — configure a UA application from file or with the fluent API.
- [OPCFoundation.NetStandard.Opc.Ua.Server](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.Server/) — build a UA server.
- [OPCFoundation.NetStandard.Opc.Ua.Client](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.Client/) and [OPCFoundation.NetStandard.Opc.Ua.Client.ComplexTypes](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.Client.ComplexTypes/) — build a client; the complex-type library adds support for complex types.
- [OPCFoundation.NetStandard.Opc.Ua.Bindings.Https](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.Bindings.Https/) — optional `opc.https` transport.
- [OPCFoundation.NetStandard.Opc.Ua.PubSub](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.PubSub/) (Beta) — publisher/subscriber model.

For improved source-level debugging, symbol packages for non-`.Debug` package IDs are published on nuget.org in `snupkg` format. `Debug`-compiled packages are retained with a `.Debug` suffix on GitHub Packages but are not published to nuget.org.

In-development builds from `master` (`2.1.0-preview.<N>.g<commit>`) are published **only** to the [GitHub Packages feed](https://nuget.pkg.github.com/OPCFoundation/index.json). nuget.org receives a version only through a manually dispatched `release.yml` run from a `release/<major>.<minor>` branch: an [approved promotion](ReleaseProcess.md#approved-promotion) of a stable release such as `2.0.3`, or a numbered [preview release](ReleaseProcess.md#preview-release) such as `2.0.0-preview.6`. `2.0.0-preview.2` to `.5` came from the earlier, retired `release/2.0.0` line and are the last previews that also put `.Debug` packages on nuget.org; see [`.Debug` packages are no longer published to nuget.org](migrate/2.0.x/packages.md#debug-packages-are-no-longer-published-to-nugetorg). To consume a numbered preview from nuget.org, use a floating version such as `2.1.0-preview.*` (once a numbered 2.1 preview is published), pass `--prerelease` to `dotnet add package`, or
select *Include prerelease* in Visual Studio. No additional package source or
credentials are required for nuget.org; the GitHub Packages feed needs a classic PAT with `read:packages`.

The full set of packages [`nuget-publish.yml`](../.github/workflows/nuget-publish.yml) produces is pinned in [`.azurepipelines/expected-packages.txt`](../.azurepipelines/expected-packages.txt). `.azurepipelines/validate-source-generator-packages.ps1` fails the build when the packed output does not match it, so adding, removing or renaming a shipped package has to be done deliberately in the same pull request. That script also validates the analyzer packages: their `analyzers/dotnet/roslyn<major>.<minor>/cs` layout, that they carry their runtime closure privately, that the model generator's auto-imported `build/<PackageId>.props` is named after the package id, and — end to end — that a standalone project consuming the packed generator with a NodeSet actually gets code generated.

For the full unsigned package set, leave `CustomTestTarget` unset and use the same
configuration and `--artifacts-path` for restore, build, and pack. Keep single-framework
validation in a separate artifacts directory. Mixing an all-framework restore with
a single-framework `pack --no-build` can leave dependency groups without matching
assemblies (`NU5128`).

The analyzer pack targets resolve each variant from its MSBuild target path. The
migration package always ships the shim for `net48`, `net10.0`, and `net11.0`. To
pack only that package after a single-framework build, first restore and build
`tools/Opc.Ua.MigrationAnalyzer.Core/Opc.Ua.MigrationAnalyzer.Core.csproj` with
`CustomTestTarget` unset.

### Supported target frameworks

The class libraries currently target:

1. .NET Standard 2.0 (`Opc.Ua.Types` and `Opc.Ua.SourceGeneration.Core` only, because the source generators load them)
2. .NET Framework 4.8
3. .NET 10.0
4. .NET 11.0

The pull-request gate *compiles* every one of these targets, but only runs the test suite on (2) and (4) to keep the feedback loop short; the remaining test matrices are covered by scheduled or manual CI. See [Running tests](#running-tests) for how to build and test a specific framework locally with `CustomTestTarget` / `tests/customtest.bat`, and [Continuous integration](#continuous-integration) for how the matrices are split.

### Supported analyzer and source generator hosts

The analyzer and source generator packages ship under `analyzers/dotnet/roslyn<major>.<minor>/cs`. The .NET SDK loads the highest folder its compiler supports and **ignores** folders above it, so an older host cleanly skips the analyzer instead of loading it and failing at generator-initialization time.

| Roslyn API | Package folder | Minimum host |
| --- | --- | --- |
| 4.14 | `analyzers/dotnet/roslyn4.14/cs` | Visual Studio 2022 17.14 / .NET 9 SDK |
| 5.0 | `analyzers/dotnet/roslyn5.0/cs` | Visual Studio 2026 18.0 / .NET 10 SDK |

The version is declared once in `roslyn.props`.

> **Adding a band below 4.14 is not just another entry in that file.** The analyzer closure — the generator, `Opc.Ua.SourceGeneration.Core` **and** `Opc.Ua.Types` — must bind against the Roslyn host's own `System.Collections.Immutable` and `System.Reflection.Metadata`. .NET satisfies a reference from a *higher* assembly version but never from a lower one, and those assemblies are supplied by the compiler, so the closure must reference the lowest version across every supported band and must never ship a copy of its own. Roslyn 4.14 and 5.0 both depend on 9.0.0, which is why `$(RoslynRuntimeVersion)` in `roslyn.props` drives the central pin and one build of the non-Roslyn closure serves both bands. Going lower — Roslyn 4.8 wants 7.x — would mean building that whole closure, `Opc.Ua.Types` included, a second time.

> Get it wrong and the failure is silent: the generator is skipped (`CS9057`), fails to load (`CS8032`) or throws `MissingMethodException` while initializing (`CS8784`) — all *warnings*, so the consumer just gets no generated code. `validate-source-generator-packages.ps1` therefore refuses any package that ships `Microsoft.CodeAnalysis*`, `System.Collections.Immutable` or `System.Reflection.Metadata`, and runs the packed down-level payload through a real compiler of that band.

### Versioning

From **2.0** onward, package versions are produced by [Nerdbank.GitVersioning](https://github.com/dotnet/Nerdbank.GitVersioning) (nbgv) from the `version.json` file at the repository root. That file holds the base version (currently `2.1.0-preview.{height}` while `master` is developing 2.1; the 2.0 line is serviced on `master20` and released from `release/2.0`) and requests [SemVer 2.0](https://semver.org/) package versions (`nugetPackageVersion.semVer: 2`); nbgv derives the version height, prerelease tag, and build metadata from the git history, and `version.props` maps the computed values onto the assembly and package version properties.

Stable (public-release) versions are produced **only** from a canonical `release/<major>.<minor>` branch (e.g. `release/2.0`, `release/2.1`) — never from `master`, a tag, or any other branch — and only at the exact commit whose `version.json` carries the plain `<major>.<minor>.<patch>` version with no prerelease label (e.g. `2.0.0`). Patch numbers increase by exactly one per release on their line (`2.0.0` → `2.0.1` → `2.0.2`); a new minor line resets the patch to zero (`2.1.0`). See **[Release process](ReleaseProcess.md)** for the full branch/version model and the step-by-step procedure for cutting a release, shipping a patch or minor version, backporting a fix, and promoting a stable candidate.

The XRegistry, WoT Connectivity, Robotics, CranesHoists, Redundancy, Positioning,
OpenUSD, and AI package families remain preview packages even when
the root version is stable. Their numeric version follows the root version:
for example, a stable `2.0.0` root produces `2.0.0-preview.N` for these
families (`N` a committed, manually curated number in `preview-version.props`
that always sorts above every already-published preview — see
[Release process](ReleaseProcess.md)) and `2.0.0` for the other packages. The
same policy applies to the Robotics, CranesHoists, Positioning, WoT
Connectivity and xRegistry MCP extensions, the Vision.OpenUsd renderer, the
opt-in GDS FDO adapter (`Opc.Ua.Gds.Fdo`) and the OpenUSD connector tools;
`_IsPreviewPackage` in `version.targets` is the authoritative list. The Vision,
MachineVision, MachineTool (including bundled WMTP), and GMS model/client/server
packages and their MCP packages follow the root version without a
forced-preview override. The other industrial MCP extensions (AMB, Machinery,
Scales, Pumps, AutoID, Device Integration and ISA-95) also follow the root
release channel. Development
versions remain prereleases. The package validation manifest
(`.azurepipelines/validate-nuget-package-set.ps1`) records the root package
version, a `preview`/`stable` `channel`, and the distinct family versions so
the signed release workflow can promote an intentional mixed-version set.

> The earlier 1.x packages used a different, spec-derived scheme in which the first two digits encoded the embedded NodeSet spec version (for example `1.5.378.x` corresponds to OPC UA spec V1.05, mapped to release branches such as `release/1.4.372`). That scheme no longer applies from 2.0 onward.

## Continuous integration

**GitHub Actions runs all CI for `master`.** [`.github/workflows/buildandtest.yml`](../.github/workflows/buildandtest.yml) runs the complete build and test workload on GitHub-hosted runners for every triggering branch, and [`.github/workflows/nightly.yml`](../.github/workflows/nightly.yml) runs the full-scope workload on the weekly schedule and on demand. [`.github/workflows/nuget-publish.yml`](../.github/workflows/nuget-publish.yml) builds, signs and publishes the packages. The other workflows in [`.github/workflows/`](../.github/workflows) cover CodeQL, container images and the opt-in stress, stability and long-haul suites.

[`CodeQL`](../.github/workflows/codeql-analysis.yml) scans the default branch daily at 06:30 UTC.
This version of the workflow does not run on pull requests or pushes. Other branches retain their own
workflow files and may still start CodeQL on those events until they are updated. To scan another
branch, select that branch when running the CodeQL workflow from the Actions tab, or use
`gh workflow run codeql-analysis.yml --ref <branch>`. This starts only CodeQL, independently of CI
and the weekly full-validation workflow.

The only Azure Pipelines definition left on `master` is the manually queued, opt-in [`.azurepipelines/onefuzz.yml`](../.azurepipelines/onefuzz.yml), kept because submission to the internal OneFuzz service requires the Azure DevOps-only `onefuzz-task`; it has no push, PR or schedule trigger. The other PowerShell helpers that remain under [`.azurepipelines/`](../.azurepipelines) are used by the GitHub Actions workflows; the directory keeps its historical name so those paths stay stable. Branches that still carry their own `azure-pipelines.yml` (`master378`, the 1.x `release/*` lines and the frozen `release/2.0.0`) keep their Azure validation; see [Azure Pipelines on other branches](#azure-pipelines-on-other-branches).

### Companion CTT evidence

The [companion CTT ledger](../tests/Conformance/readme.md) tracks the authored `ctt-tests.md`
procedures at the revisions listed in
[`sources.json`](../tests/Conformance/sources.json). This is
separate from the licensed reference-server CTT regression workflow.
The ordinary check needs Python 3.10 or later, Git and the checkout. It does
not access member repositories.

```powershell
$ctt = 'tests\Conformance'
python -B -m unittest discover -s $ctt
python -B "$ctt\ledger.py"
```

For an authorized source audit, place the exact original bytes of each
`source/<part>/ctt-tests.md` in a local directory outside the checkout as
`<part>.md`. Run `python -B "$ctt\catalog.py" $archive` to verify all source
and index hashes. `--write` restores these indexes from the pinned inputs.
Do not check in the original text, private test vectors, or runner logs.
A new edition requires explicit review of the model pins, changed procedures
and their evidence, not just a regenerated inventory.

The 15 catalogs use canonical case IDs across parts. Projection cases moved to
Model Mapping; NodeSet conversion and archival cases moved to Model Exchange.
`splitFrom` records the cited predecessor IDs, not proof that a predecessor's
assertions cover a new trial. Inspect `controls` ranges, role-specific contracts,
conditional steps and continuations. Each procedure digest includes the text
of its shared controls. Changing a control reopens the affected mappings even
if the procedure row did not change. Do not pair action and result numbers by
position or count supplementary consumer cases as Server conformance units.

`transition.json` binds the reviewed prior source manifest and evidence to the
new manifest by SHA-256. Check the transition with `ledger.py --base <old-head>`
even when the PR base predates the ledger. Review every revised or introduced
ID and any replacement test. A changed expected result can invalidate its old
ordinal without retiring the test, fixtures, variants, roles or execution lanes.
In `variantReplacements`, use an empty key for a previously unparameterized
method. When a trial splits, list every replacement display name in an array.
Each replacement must remain mapped and pass in every required lane. A `null`
replacement retires a trial and requires a `retirementReasons` entry.
When both manifests match, the normal per-observation regression checks apply.
For a stacked branch, `stackEvidence` binds each reviewed predecessor commit
to its own evidence digest. Its extra tests must pass the same comparison.
When upstream changes during implementation, keep the original comparison
and add a `checkpoints` entry keyed by the intermediate source manifest's
SHA-256. Review its own introduced and revised IDs, including changes to
supplements and prerequisites. Both comparisons must reach the same target.
Do not transfer a receipt from an earlier checkpoint to the new edition.
`models` pins the actual SDK build. A different `targetModels` entry records
an outstanding model change. `requiredArtifacts` lists additional owner files
by source part and upstream path. Until each exact blob is among the verified
build inputs, strict acceptance remains blocked. In particular, the WoT
Connectivity NodeSet does not provide the separate Model Exchange annotation types.

Review the fixture, preconditions, every action and observable result,
conditional trials, roles and cleanup. Record the case in
[`evidence.json`](../tests/Conformance/evidence.json). Use the
numbered expected results (`E1`, `E2`, ...) or `E1` for a table's result
cell, plus `S` and the source line for a separate control. Use the original
test project, source path, fully qualified method, and exact NUnit display
names in `variants` for parameterized cases. For parameterized fixtures
include each fully qualified TRX class name in `fixtures`; every combination
must pass. For a `TestCaseSource` using `SetName`, include the C# interpolated
name pattern in `nameTemplate` as well as the exact names in `variants`.
Describe what is asserted. A structural check is only partial evidence for
a procedure that requires a live server.
If it establishes a precondition or part of a result but no complete
numbered observation, use an empty `observations` list on a partial case.
CI still requires that supporting test to run and pass.
Mark the case implemented only after verifying that the linked tests cover
the whole scenario. Keep incomplete cases open with an owner and next action.
The `fileSha256` value hashes the reviewed UTF-8 source after stripping the BOM
and normalizing line endings to LF. Review the assertions again before
updating a digest. Use `python -B "$ctt\ledger.py" --write` to regenerate
the Markdown; changes to the report alone will fail validation.

Use the **Open procedures** table in each part as the implementation plan.
Start with partial cases: extend the existing fixture so that the same
operation proves the missing outcome, including any required negative
side effects. For missing cases, add the smallest independent fixture that
can perform the whole procedure. For blocked cases, establish the named
prerequisite first. A disabled provider, unavailable archive or outstanding
specification review is not a passing control.

Record each test's `change` relative to the initial audit: `new`, `enabled`,
`strengthened`, or `existing` (the default). Include the applicable Windows
and Linux lanes. A Windows-only method or fixture must carry NUnit's explicit
`[Platform("Win")]` restriction. Require .NET Framework 4.8 when the project
and test compile for that target.

The PR workflow checks for lost evidence relative to its base, records
the exact TRX variants for each required platform, and checks them together
in the build-and-test summary. A missing, skipped or duplicate execution is
not a pass. CI requires a receipt from every non-macOS test shard, even
one with no mapped tests. Rerun the full workflow rather than mixing
receipts from different attempts. To replay a run, check out the tested
commit, put its `companion-ctt-*` JSON artifacts in a directory and use
the workflow run ID and attempt number:

```powershell
python -B "$ctt\ledger.py" --receipts $directory --revision $testedSha --run "$runId.$attempt"
```

Pass `--shards` with the JSON array of matrix entry IDs to check the full
shard inventory. `--execution-report ctt-execution.json` produces the same
two lists as the `ctt-execution-<attempt>` CI artifact. Each implemented
case lists its passing variants by platform. Open cases retain their gap
and owner even if all their supporting tests passed.

For local feedback, use `--receipts` with `--lane linux-net11.0` and the
corresponding receipts only. This checks all mapped variants on that lane,
not other lanes. It cannot produce a combined report or pass `--strict`.
Classify outstanding work in `gapType` as `implementation`, `automation`,
`external`, `human`, `specification` or `specification-cost`. For the last two,
record the owning specification issue URL in `issue`.

Add `--strict` for final acceptance: every case must be implemented and
all mapped tests must have passed. The interim regression check allows
existing gaps but never treats them as automated coverage.

### What runs where

One table describes the entire migrated workload: `$Profiles` and `$BuildProfiles` in [`.github/scripts/get-ci-matrix.ps1`](../.github/scripts/get-ci-matrix.ps1). Both workflows call that script, so a profile added there appears in both without editing any YAML.

| | Pull request (`buildandtest.yml`) | Full scope (`nightly.yml`) |
| --- | --- | --- |
| Test profiles | Windows net48, Windows/Linux net11.0; macOS net11.0 only on pushes to `master`, `main`, `master378`, `master20` and `release/*` (pull requests and other branches cover macOS through the Native AoT legs alone) | Windows net48, Windows/macOS net10.0, the net10.0 Debug legs, and the tiers that lift the category filter (on net10.0) |
| Solution builds | every `.slnx` on Windows for net48/net10.0/net11.0 × Debug/Release, `UA.slnx` on Linux for net10.0/net11.0 | every `.slnx` on Windows for net48/net10.0/net11.0 in Release and net48/net11.0 in Debug, plus the Linux legs (net10.0 and net11.0) |
| Native AoT | linux-x64, osx-x64, osx-arm64, each on net10.0 and net11.0 | the above plus win-x64 |
| Coverage | project floors and the graduated patch gate | project floors only |
| Trigger | every push and pull request | weekly schedule and `workflow_dispatch` |

A profile pins its target framework through `CustomTestTarget`, not `--framework`, because that is the mechanism [`targets.props`](../targets.props) uses.

The project fan-out is **batched**: each matrix entry carries several projects that [`.github/scripts/run-dotnet-tests.ps1`](../.github/scripts/run-dotnet-tests.ps1) runs in sequence, keeping per-project results and per-project timeouts. Batches are packed by **duration**, not by count. Every batch pays a fixed cost of several minutes (checkout, SDK install and the cold build of the shared dependency graph), while each further project in it only adds an incremental build of under a minute plus its tests. So projects are packed, in path order, up to `BatchTargetMinutes` (30) of weight from [`.github/ci-test-durations.json`](../.github/ci-test-durations.json), with at most as many projects as the job timeout can budget for. Path order keeps related projects (`PubSub.*`, `Redundancy.*`, `WotCon.*`) together. Packing two projects per job, as before, spent almost half of the pull-request matrix recompiling the same assemblies.

The weights only steer balance, never what runs: a project missing from the table is weighted with its `defaultMinutes`. Each weight is the slowest pull-request profile's test minutes, rounded up, plus one minute of incremental build. The executor records every project's build and test seconds in `batch-summary.json` and in the job summary, so the table can be refreshed from any run:

```bash
gh run download <run-id> --pattern 'dotnet-results-*' --dir ./ci-results
./.github/scripts/update-test-durations.ps1 -ResultsPath ./ci-results -Source 'Run <run-id>'
```

GitHub refuses to start a run whose matrices expand past 256 jobs, and the limit cannot be raised. If the packed matrix would not fit, the target is raised until it does, so the matrix adapts as test projects are added instead of silently truncating. [`CiMatrixScriptTests`](../tests/Opc.Ua.Tools.Tests/CiMatrixScriptTests.cs) checks that both scopes fit, every `*.Tests.csproj` is scheduled or explicitly excluded, project/profile/shard workloads are unique, and narrowed matrices remain nonempty.

The executor fails a project when its build fails, when the TRX counters report any failure, when a test fixture's setup or teardown fails, when it produces **no** TRX at all, when nothing in it actually ran, or when it outlives its per-project ceiling. A "no tests ran" outcome is a failure, not a pass — and that includes a suite whose tests were *all* skipped, which records a non-zero total while verifying nothing.

Each project or filtered shard has a **45-minute test-execution budget**.
Server.Tests runs the native NodeManager lifecycle fixture separately from the
remaining tests on net10.0 and net11.0; net48 uses finer-grained shards.
Long-running WoT/sample suites use exhaustive, non-overlapping filters instead
of larger project-specific timeouts. For example, the modern WoT sample suite
separates ordinary cases, full generation replacement, and native comparisons.
The matrix records each shard and its filter; no test is dropped to fit a budget.

NUnit projects use `tests/nunit.runsettings.xml` when `dotnet test` runs without
an explicit settings file. That file and the coverage settings both set
`AssemblySelectLimit` to `2147483647`. CI also passes the setting on the
command line. It does not apply to TUnit or NativeAOT test runs.

With the adapter's default command-line settings, an unfiltered `dotnet test`
run does not hit the 2,000-case limit just because the assembly contains more
tests. For a non-category filter, the adapter can drop the selection if
discovery loads more cases than the limit. The adapter also checks the list
length when it builds a filter from individual test cases. The engine can
then run tests outside the shard even if VSTest omits them from the TRX.
For a large filtered run with another settings file, set the limit in that
file or append `-- NUnit.AssemblySelectLimit=2147483647` to `dotnet test`.

The executor measures build and test time separately. Builds do not consume the
test-execution budget, but remain bounded by the overall job timeout. The matrix
sets that timeout to `20 + projectCount × perProjectTimeout` minutes, including
20 minutes for setup/build overhead. Per-test hang guards are independent and
can vary by shard. A batch exceeding the job ceiling fails matrix generation
rather than having its timeout silently clamped.

The verdict comes from the emitted TRX rather than from the `dotnet test` exit code, and lives in [`.github/scripts/get-test-verdict.ps1`](../.github/scripts/get-test-verdict.ps1) so it can be tested on its own — see [`CiTestVerdictTests`](../tests/Opc.Ua.Tools.Tests/CiTestVerdictTests.cs). A failed fixture setup or teardown, such as the assembly-level certificate leak check in a `[OneTimeTearDown]`, is not a test result, so no counter records it: the NUnit adapter writes it to the TRX as a run message (`TearDown failed for test fixture …`), and the verdict rejects it whatever the exit code says. A non-zero exit is tolerated when, and only when, the results record at least one **passing** test, no failure, error, timeout, abort or `passedButRunAborted`, and no failed fixture setup or teardown. That combination means the host died during process **exit**, after the last test and every teardown had already run; failing it would report a false red. It is not a macOS quirk — Windows hosts do it too (run 35714133848, `test-windows-net48 (5/30)`: `Opc.Ua.Client.Tests` reported 256 passed, 0 failed, host exit 1). A host that dies mid-run leaves a non-zero counter and is still rejected, and a run in which every test was skipped is rejected whatever the exit code says. Every tolerated run raises a warning annotation and is labelled in the job summary, so a host that keeps dying stays visible.

#### Why a project can be skipped

`RestrictForLegacyTfm` in [`targets.props`](../targets.props) turns a project that does not support the requested `CustomTestTarget` into an empty shell with `IsTestProject=false`. Running `dotnet test` against one of those produces no TRX, which the executor treats as a failure — so it first probes `dotnet msbuild -getProperty:IsTestProject` and records the project as **not applicable** instead. Those rows appear in the job summary so maintainers can identify projects that are no longer applicable to any profile.

### Test tiers

The pull-request profiles filter out `TestCategory=LongRunning` and `TestCategory=Stress`.

Linux UaLens tests require the agent's installed `xvfb-run` and run under a virtual X server. The shared
GitHub batch executor retains the normal test selection, coverage, diagnostics,
and result gates, and fails explicitly if Xvfb is unavailable. The GitHub executor includes the virtual display
in the existing per-project timeout and process-tree cleanup.
Each Linux test process also receives its MSBuild `TargetDir` and packaged
`runtimes/linux-x64/native` directory on `LD_LIBRARY_PATH`, ahead of inherited
entries. This lets the system loader resolve transitive ELF dependencies without
changing the parent process's environment.

The tiers those filters leave out run elsewhere:

| Tier | Where it runs |
| --- | --- |
| `LongRunning` categories in mainline projects | `linux-long-running` profile, `nightly.yml` only |
| `Opc.Ua.Subscriptions.Durable.Tests` | `windows-durable` / `linux-durable` profiles, `nightly.yml` only |
| `Opc.Ua.Stress.Tests` (`ChaosTCP`) | [`.github/workflows/stress-test.yml`](../.github/workflows/stress-test.yml), opt-in |
| `ConnectionStability` in `Opc.Ua.Sessions.Tests` | [`.github/workflows/stability-test.yml`](../.github/workflows/stability-test.yml), opt-in |
| `SampleHaLongHaul` in `Opc.Ua.Redundancy.Samples.Tests` | [`.github/workflows/sample-ha-longhaul.yml`](../.github/workflows/sample-ha-longhaul.yml), opt-in |
| `Opc.Ua.Aot.Tests` and the `.Historian` / `.Mcp` companions | `aot-test` job (both workflows) — published and run as native executables, not through `dotnet test` |
| `Opc.Ua.OneFuzz.Validator.Tests` | `fuzz-drop` job — it pins net10.0 to match the drop it validates |

The opt-in workflows run on their schedule, on demand from the Actions tab, and on a pull request that carries their label. Like `interop` for the [foreign stack interop](../.github/workflows/interop-foreign.yml) run, the label is not a required check: add it to start a run, and each later push to the pull request restarts it, cancelling the run in progress. Adding an unrelated label does not restart it.

| Label | Workflows | Pull-request run |
| --- | --- | --- |
| `stress` | Stress Tests | ChaosTCP with a random seed (in `chaos-seed.txt` of the results artifact) |
| `soak` | Connection Stability Test, Sample HA Long-Haul Test | 30 minutes stability; 15 minutes per HA scenario (the schedules run 90 and 60) |
| `interop` | Foreign stack interop | Every peer, as nightly |
| `performance` | Server Load Floors | The [`perf/regression`](../perf/regression/README.md) load floors, 3 rounds, as nightly |

Each opt-in workflow fails when its filter matched no test, so a moved or renamed test cannot leave it green while testing nothing.

### Running the full scope

`nightly.yml` runs weekly at Sunday 02:00 UTC. You can also start it from the Actions tab (or `gh workflow run nightly.yml`) with:

| Input | Effect |
| --- | --- |
| `include_macos` | Include the macOS profiles (default `true`) |

It uploads a `workload-manifest` artifact recording every (project × profile) tuple the run intended to cover, so a run's scope can be compared against another inventory instead of inferred from job names.

#### The fuzz crash corpus

The checked-in corpus under [`fuzzing/`](../fuzzing) runs on every pull request. The full **crash corpus** — about 22k inputs from earlier fuzzing campaigns, formerly the Azure secure file `FuzzingArtifacts.zip` — lives on the orphan branch `fuzz-corpus` and takes too long to replay per pull request. The `crash-corpus` job in `nightly.yml` checks out a commit of that branch pinned in the workflow (`FUZZ_CORPUS_COMMIT`), overlays it onto the matching `fuzzing/` projects and runs `Opc.Ua.Encoders.Fuzz.Tests` on every non-macOS profile. It needs no secrets, and the nightly summary fails if it was skipped. See [`fuzzing/CrashCorpus.md`](../fuzzing/CrashCorpus.md) for how to add inputs and update the pin.

### Required checks and coverage

Three concerns are deliberately kept apart:

| Concern | Check | In the branch ruleset? |
| --- | --- | --- |
| Every build and test passed | **`build-and-test summary`** | **Yes — required** |
| Every sample container image built | **`images summary`** | **Eligible — require it** |
| Coverage meets the thresholds | **`code coverage`** | **No — advisory** |

`build-and-test summary` is a single rollup job on purpose. The jobs underneath it are matrix-generated, so their names change whenever a test project or a profile is added; requiring a generated name would break as soon as the matrix changed. The job runs on `always()` and inspects `needs.*.result` itself, calling `exit 1` on anything that is neither `success` nor `skipped` — a failing dependency therefore shows as a red X.

`always()` is not optional here: a job *skipped* because a dependency failed surfaces to GitHub as `skipped`, and a required check reporting `skipped` is treated as **satisfied**. Without `always()` the rollup would wave a red build straight through.

For the same reason the workflow carries no `paths:` filter. A workflow filtered out by `paths` never reports its checks at all, and a required check that never reports leaves a pull request permanently "Expected — waiting for status to be reported". The decision is applied inside the `discover` job instead: a docs-only pull request skips the expensive jobs and still gets a legitimate green summary.

That decision is a **deny-list**, not an allow-list of build inputs, and it lives in [`.github/scripts/get-path-relevance.ps1`](../.github/scripts/get-path-relevance.ps1) so it can be tested — see [`CiPathRelevanceTests`](../tests/Opc.Ua.Tools.Tests/CiPathRelevanceTests.cs). It fails dangerously in one direction only: calling a real change irrelevant skips the build, test and AoT jobs while the required summary still reports **success**, so a broken change merges behind a green check. An allow-list of extensions cannot be kept complete — the source generators consume `.xml` and `.csv` design files (the `AdditionalFiles` items in [`src/Opc.Ua.WotCon/Opc.Ua.WotCon.csproj`](../src/Opc.Ua.WotCon/Opc.Ua.WotCon.csproj)), test projects carry XML and JSON fixtures, and `.editorconfig` is enforced at build time. Only Markdown and the `docs/` tree, which holds nothing but Markdown and images, are skippable; everything else builds.

[`.github/workflows/docker-image.yml`](../.github/workflows/docker-image.yml) (`Images CI`) follows the identical pattern for the sample container images. Its build legs are named `build-and-push-image (refserver)`, `(boilerserver)` and so on, so they cannot be pinned in a ruleset either; **`images summary`** is the fixed name that rolls all of them up. One broken image fails it, because a matrix job aggregates to `success` only when every leg succeeded. Its `pull_request` trigger carries the same branch list as the `CI` workflow and no `paths-ignore`, so both gates report on exactly the same set of pull requests; the docs/tests exclusion moved into its own `discover` job. A `publish-samples` job compiles every sample once, natively, and the image legs only copy that output into the multi-platform images. See [Container support](ContainerReferenceServer.md#other-published-sample-images). Add `images summary` to the ruleset alongside `build-and-test summary`.

The coverage check reports a clean failure when the thresholds are missed, so a miss is visible on the pull request, but it never blocks the merge. Do not add it to the ruleset — that would make a coverage dip unmergeable, which is not the intent.

> `build-and-test summary` is the only required check on `master`.

#### How coverage is measured

Every test matrix entry collects coverage while it runs and publishes its raw Cobertura fragment as an artifact. The coverage job then downloads every fragment the run produced, merges them **once** with ReportGenerator, and evaluates the merged report. It never re-runs the tests — doing so serialises a suite that was deliberately fanned out across matrix jobs and blows the job timeout.

Before merging, [`.github/scripts/normalize-coverage.ps1`](../.github/scripts/normalize-coverage.ps1) copies the fragments to a separate empty directory and converts each valid line hit count to zero or one. Negative, missing or malformed counts reject the input. Raw artifacts retain their original execution counts; source paths and branch evidence are unchanged. The pinned ReportGenerator 5.5.11 merges the presence copies to avoid Int32 overflow when large positive counters are added. Merged hit counts represent fragment presence, not execution frequency; use the raw artifacts for frequency analysis. Coverage floors are unchanged.

The copied reports also pass through
[class-identity preparation](../.github/scripts/prepare-coverage-class-identities.ps1).
ReportGenerator identifies a partial type's files by basename, so two distinct
`ApplicationConfiguration.cs` files would otherwise share coverage incorrectly.
Temporary file-qualified class names keep those files separate across shards.
The merged Cobertura and HTML reports restore the original class names before
publication and gate evaluation. Source paths, method data and branch evidence
are not rewritten. The gate maps absolute Windows and Unix source paths from
other runners to this checkout before comparing them with the Git diff.

Generated `*.g.cs` files are excluded by file name, not by attribute. An attribute on the generated part of a partial type applies to the whole type, so `ExcludeFromCodeCoverage` there would also drop the hand-written part (for example `State/ConditionState.cs`) from the report. `Directory.Build.props` therefore defines `OPCUA_COVER_PARTIAL_TYPES`, which makes the source generator leave the attribute off partial types. Projects outside this repository do not define it and keep the attribute, unless they opt in the same way. Coverlet assigns a method to the file of its first statement, so a generated constructor of a type with hand-written field initializers can still carry `*.g.cs` lines into a raw fragment; the merge removes them with `-filefilters:-*.g.cs`.

Coverage is collected only on .NET 8.0 and newer hosts. `coverlet.collector` 10.x ships build assets for net8.0+ only, so a .NET Framework test host cannot load the `XPlat Code Coverage` collector at all — VSTest merely warns and writes nothing. The expander therefore never requests coverage on a `net4*` profile, and `CiMatrixScriptTests` asserts that. The long-running and durable tiers also opt out: they re-run projects the filtered legs already covered, so folding their numbers in would double-count them.

The evaluation is [`.azurepipelines/check-coverage.ps1`](../.azurepipelines/check-coverage.ps1), driven by [`coverage-thresholds.json`](../coverage-thresholds.json):

Every measured line must supply a non-negative integer hit count. Missing, negative or malformed counts reject the report, even when the configured coverage floor is zero. Large counts are not narrowed to 32-bit or 64-bit integers. When several classes report the same source line, the gate retains its maximum hit count rather than adding the counts.

| Check | Behaviour |
| --- | --- |
| **Project floor** | Total line and branch rates must meet the absolute floors in `coverage-thresholds.json`. The `ignore` globs are applied here too, so samples, tests and generated code do not count. |
| **Patch coverage** | On pull requests, lines you added or modified must reach a floor that is **graduated by how much changed** — see below. The uncovered changed lines are listed by file. |
| **Baseline delta** | Reports how total coverage compares with the recorded `baselineLineRate`. Warning only, even within this advisory check. |

Ratchet `minimumLineRate`, `minimumBranchRate` and `baselineLineRate` **upward** as coverage improves; never lower them to turn a red check green.

> The script lives under `.azurepipelines/` for historical reasons only; it is not Azure-specific.

Two things about the `ignore` globs regularly catch people out. `samples/**` is ignored, so a sample can carry
tests for its own sake — a wrong kinematics solver would make a sample lie — without those lines counting
toward the patch gate. `fuzzing/**` is ignored too: the fuzz harnesses are never collected, so without the glob a
patch that touches only `fuzzing/` and `tests/` would fail as a diff/report path mismatch. `tools/**` is **not** ignored, so anything you change under `tools/` is measured like
product code, and an assembly no test project references contributes changed lines that are counted as
**uncovered** because no report mentions them. If you add code there, make sure a test project loads the
assembly, or the patch gate will read far lower than the per-file numbers suggest.

##### Patch coverage is graduated by patch size

A coverage percentage over a handful of lines carries almost no information. One uncovered line in a two-line fix reads as 50%, and a flat floor would fail it — which teaches authors to ignore the check rather than act on it. So the requirement scales with how much actually changed:

| Coverable changed lines | Floor | Below the floor |
| --- | --- | --- |
| 1 – 10 | 50 % | :warning: **warning**, check still passes |
| 11 – 100 | 60 % | :warning: **warning**, check still passes |
| more than 100 | `patch.target` − `patch.threshold` (75 %) | :x: **failure** |

Only changes larger than the last band can fail the patch check. At that size the percentage is meaningful, and a large untested change is exactly what the check exists to catch. Below it you still get a warning naming the uncovered lines, so the signal is never silent — it just does not block.

The bands live in `patch.bands` in [`coverage-thresholds.json`](../coverage-thresholds.json). They are consulted in order and the first band whose `maxChangedLines` covers the patch wins; set `enforced: true` on a band to make it blocking. Anything larger than the last band falls through to `patch.target` − `patch.threshold` and is always enforced.

Remember that the coverage check as a whole is advisory and stays out of the branch ruleset — an enforced band produces a red `Code coverage` check, not a blocked merge.

##### Codecov

The merged report is also uploaded to [codecov.io](https://codecov.io), which is where the pull-request comment, the file-by-file diff view and the coverage trend live. **Codecov does not gate.** Both of its status checks are `informational: true` in [`codecov.yml`](../codecov.yml), because two gates with two sets of thresholds would eventually disagree about the same pull request and the easier one to silence would win. The rules that actually decide are the ones above.

The upload carries the `actions` flag. It is optional and never fails a build: turn it off with the `ENABLE_CODECOV` workflow `env` (default `'true'`); it is also skipped when the `CODECOV_TOKEN` secret is unavailable, as on fork pull requests.

Keep the `ignore` list in `codecov.yml` in step with the one in `coverage-thresholds.json`, or the two will report on different code.

#### Where the numbers appear

The script renders a markdown summary, so you never have to open a raw log to see why coverage moved. It is appended to the run's job summary and posted as a single sticky pull-request comment that is updated in place on each run. Threshold misses additionally appear as run annotations. On a pull request **from a fork or Dependabot** the token is read-only, so the comment is skipped and only the job summary is written. The merged HTML report is published as a `coverage-report` artifact.

> A full-scope `nightly.yml` run reports different numbers from a pull-request run, and that is expected: it merges a different set of profiles.

To reproduce a CI coverage failure, use the same test fragments and checkout as
the failing run. Download the `dotnet-results-*` artifacts into
`coverage-artifacts`, then run the **Merge coverage report** step from
[`buildandtest.yml`](../.github/workflows/buildandtest.yml) (or
[`nightly.yml`](../.github/workflows/nightly.yml) for a nightly run) locally.
That step normalizes hit counts, prepares file identities, merges with
ReportGenerator 5.5.11, and restores the original file identities. The
standalone scripts in `tests` produce a local report, not this CI report.

Run the gate against the resulting report. Replace `master` with the run's
base ref if it compared against a different branch:

```powershell
./.azurepipelines/check-coverage.ps1 -CoberturaPath ./CodeCoverage/Cobertura.xml -BaseRef master -SummaryPath ./coverage-summary.md
```

Omit `-BaseRef` to check only the project floor, and `-SummaryPath` to skip the markdown summary.

### Reproducing a CI leg locally

Both workflows delegate to the same two scripts, so any leg can be reproduced without a runner. Expand the matrix to see what a scope covers:

```powershell
./.github/scripts/get-ci-matrix.ps1 -Scope pr -ManifestPath ./pr-manifest.json
```

Then run one entry's projects exactly as CI would:

```powershell
./.github/scripts/run-dotnet-tests.ps1 `
    -Projects 'tests/Opc.Ua.Core.Tests/Opc.Ua.Core.Tests.csproj' `
    -CustomTestTarget net10.0 -Framework net10.0 -Configuration Release `
    -Filter 'TestCategory!=LongRunning&TestCategory!=Stress' `
    -ResultsDirectory ./TestResults
```

Add `-Coverage` to collect Cobertura fragments, and `-QuietOutput` to redirect child output to a log file instead of the console.

### Pull requests from outside contributors

GitHub Actions applies its "Approve and run workflows" gate to outside contributors and to the **GitHub Copilot coding agent**: a maintainer reviews the change and then approves the workflow run.

### Azure Pipelines on other branches

`master` no longer carries `azure-pipelines.yml`, `azure-pipelines-preview.yml` or the Azure CI templates, so a push to `master` (or to a branch cut from it) gives those Azure definitions nothing to run. The OneFuzz definition, which points at `.azurepipelines/onefuzz.yml`, is unaffected and stays manual. The Azure DevOps definitions themselves live in the Azure DevOps portal, not in this repository. Disabling their `master` triggers there (definition 14's push trigger and service-side schedule, definition 16's build-completion trigger, and the stale definition 13) is an administrator task and stops any residual "file not found" runs. Preserve the definitions, their artifacts, feeds, secure files, pools and service connections — `master378`, the 1.x `release/*` lines and the frozen `release/2.0.0` keep their own copy of `azure-pipelines.yml` and still use them.

> **Before cutting a canonical `release/2.<minor>` branch:** the `Release` ruleset requires `OPCFoundation.UA-.NETStandard` for *every* `refs/heads/release/*`. A new 2.x branch is cut from `master` and has no Azure pipeline, so that Azure context would never report and would block every pull request into the new line. Exclude the new ref from that ruleset — or add a 2.x ruleset requiring `build-and-test summary` — as part of creating the branch. The existing 1.x lines and the frozen `release/2.0.0` keep their own copy of `azure-pipelines.yml` and must keep the Azure requirement.


## Contributing and pull requests

- Fork the repository (or, if you have write access, push a branch prefixed with your username) and open a pull request. You must agree to the [Contributor License Agreement](https://opcfoundation.org/license/cla/ContributorLicenseAgreementv1.0.pdf); the "I AGREE" prompt appears automatically on your first PR. See [CONTRIBUTING.md](../CONTRIBUTING.md).
- Before submitting: relevant tests pass, code analysis is clean (no new warnings), the change keeps backward compatibility, and security implications are reviewed.
- The pull-request template asks you to confirm the CLA, added tests/coverage, documentation, a warning-free build, green CI, and that all applicable CodeQL findings are fixed. On `master`, CodeQL scans run on their daily schedule or by manual dispatch, not as PR checks. For a pull request that changes C# source files, the template also asks you to run the `UA.slnx` suite on **.NET Framework 4.8** and **.NET 10.0** before opening the pull request.
- You can run the `opc-ua-codestyle-enforcer` agent to drive analyzer warnings to zero before opening the PR.

## Related documentation

- [Documentation index](README.md) — all topic guides.
- [Diagnostics](Diagnostics.md) — telemetry context, logging runtime, metrics, audit events, server diagnostics nodes, and packet capture.
- [Dependency Injection](DependencyInjection.md), [Certificates](Certificates.md) / [Certificate Manager](CertificateManager.md), [NativeAOT](NativeAoT.md), [Migration Guide](MigrationGuide.md), [What's New in 2.0](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/WhatsNewIn2.0.md).
- [Fuzz testing](../fuzzing/Fuzzing.md).

Fuzz replay has a dedicated GitHub Actions matrix and a local
[`fuzzing/Scripts/test-fuzzing.ps1`](../fuzzing/Scripts/test-fuzzing.ps1) entry point.
It covers the modern framework matrix and applicable .NET Framework 4.8 projects, including
seed-, dictionary- and script-only changes. Target inventory and fork behavior mappings belong
in `fuzzing/fuzz-targets.json`, not hardcoded test-count floors. The dedicated
`fuzz-parity.runsettings` includes generated protocol methods in fuzz-only coverage; it does not
alter the general coverage policy. Fuzz scripts also set `FuzzCoverage=true` to omit generated
data-type coverage-exclusion attributes only in those builds; an include filter alone cannot
override a compiled exclusion attribute. Internal OneFuzz drops must remain uninstrumented locally
and require owner-supplied configuration and actual worker execution evidence.
