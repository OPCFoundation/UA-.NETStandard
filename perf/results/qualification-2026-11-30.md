<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# NodeManager lifecycle release qualification (2026-11-30)

This file records the release qualification gates for the merged NodeManager lifetime redesign:
#4982, #5011 (merged as `d8e5e29cd`) and the follow-ups #5168, #5169, #5182, #5183 and #5206. The
tracking issue is #4931. These gates were still open after the #5011 merge: stress Contract and
Integration on the merge, the analyzer and formatting disposition, and the matched lifecycle
coverage comparison.

**Result: every gate passed. The runs found no product failure and no regression.** This branch
also clears every `dotnet format` finding in Opc.Ua.Types, Opc.Ua.Server, Opc.Ua.WotCon.Server,
Opc.Ua.Server.Tests and Opc.Ua.WotCon.Tests. After it, `dotnet format --verify-no-changes` and
`dotnet format analyzers --verify-no-changes` pass on all five projects. The fixes change only
whitespace, import order, blank lines and doc comments. There is no code change.

## Setup

| | |
|---|---|
| Tested source | master `567363fad` (2026-11-30). Coverage ran on `5cd5c73f7`, which is `567363fad` plus the formatting commit from this branch. That commit changes whitespace only. |
| Baseline | `233b3930e`, the last master commit before #5011 |
| Host | Windows 11, 24 logical cores, SDK 11.0.100 (`global.json`), shared with benchmark sessions. Stress runs held `bench.lock`. |
| TFM | net10.0. The stress project targets net10.0 and net11.0 only. With `CustomTestTarget=net48` it becomes a placeholder with no tests (see its `.csproj`), so there is no net48 stress run. |

## Gate 1: stress suites

All runs used `tests/Opc.Ua.Stress.Tests` built in Debug for net10.0, on master `567363fad`.

| Selection | Command (in `tests/Opc.Ua.Stress.Tests`) | Passed | Failed | Skipped | Duration |
|---|---|---|---|---|---|
| Contract + Integration | `dotnet test -c Debug -f net10.0 -p:CustomTestTarget=net10.0 --filter "Category=Contract\|Category=Integration"` | 45 | 0 | 0 | 1 m 4 s |
| ChaosTCP, seeded | the same, with `--filter "Category=ChaosTCP"` and `OPCUA_CHAOS_SEED=5011` | 6 | 0 | 0 | 6 m 55 s |
| Subscription conformance stress (extra) | the same, with `--filter "Category=Conformance&Category!=LongRunning"` | 154 | 0 | 0 | 2 m 45 s |

- **Seeded selection.** The #5011 selection was 39 Contract, 6 Integration and 6 ChaosTCP (#4931,
  "Qualification and performance"). The same 45 + 6 tests pass on current master. #5011 did not
  record its seed. This run used seed 5011, set through `OPCUA_CHAOS_SEED`, the environment
  variable that `TransparentReconnectChaosTests` reads.
- **No failures**, so there was no bisect against `d8e5e29cd` or `233b3930e`.
- **Coverage gap.** Contract, Integration and ChaosTCP exercise the client channel manager and
  reconnect against a static server. None of them adds, reloads or removes a NodeManager while
  traffic runs. The extra Conformance run covers the server's subscription and publish path,
  which #5206, #5182 and #5183 touch, but it doesn't exercise the lifecycle either. Gate 3's test
  run covers the lifecycle itself: 2,670 of 2,670 tests passed on master.
- **Not run:** Soak and the LongRunning Conformance cases, plus net11.0.

## Gate 2: analyzer and format disposition

### Release build with analyzers

The repository builds with `TreatWarningsAsErrors`, `AnalysisMode=all` and
`AnalysisLevel=preview` (`common.props`). These builds turned off warnings-as-errors so that every
diagnostic would be listed instead of stopping at the first one.

| Project | Configuration | Warnings | Errors |
|---|---|---|---|
| `src/Opc.Ua.Types` | Release, all TFMs | 0 | 0 |
| `src/Opc.Ua.Server` | Release, all TFMs | 0 | 0 |
| `src/Opc.Ua.WotCon.Server` | Release, all TFMs | 0 | 0 |
| `tests/Opc.Ua.Server.Tests` | Release, net10.0 and net48 | 0 | 0 |
| `tests/Opc.Ua.WotCon.Tests` | Release, net10.0 and net48 | 0 | 0 |

Command:
`dotnet build <project> -c Release [-p:CustomTestTarget=<tfm>] -p:TreatWarningsAsErrors=false -p:CodeAnalysisTreatWarningsAsErrors=false`

### `dotnet format --verify-no-changes`

The check covered the same five projects, with `dotnet format <project> --verify-no-changes --no-restore`.
No CI workflow runs `dotnet format`, so findings build up unnoticed. The run found 163 unique
findings. `git blame` at `567363fad` attributes them by commit:

| Introduced by | Findings |
|---|---|
| #5011 (`d8e5e29cd`) | 3 |
| #4982 (`4a78fe779`) | 1 |
| #5168, #5169, #5182, #5183, #5206 | 0 |
| Other commits (WoT runtime #4757: 50, #4834: 37, SPDX #5135: 11, others ≤ 6 each) | 159 |

**The lifecycle sources `src/Opc.Ua.Server/NodeManager/Lifecycle/` and `NodeManagerGeneration.cs` have no findings.**

Findings by project and rule:

| Project | WHITESPACE | IMPORTS | FINALNEWLINE | RCS0009 | RCS1139/RCS1142 | CA1001 | CA1859 | CA2012 |
|---|---|---|---|---|---|---|---|---|
| `src/Opc.Ua.Types` | | 1 | 1 | | | | | |
| `src/Opc.Ua.Server` | 6 | 1 | | | | | 1 | |
| `src/Opc.Ua.WotCon.Server` | 18 | 2 | | | | | 1 | |
| `tests/Opc.Ua.Server.Tests` | 27 | 4 | | 23 | 2 | 6 | 18 | 1 |
| `tests/Opc.Ua.WotCon.Tests` | 27 | 3 | | 4 | 1 | 10 | 3 | 2 |
| `tests/Opc.Ua.Types.Tests` (pulled in by reference) | | | | 1 | | | | |

How each finding is dispositioned:

- **Fixed on this branch: all 121 style findings, in 49 files.** These are the WHITESPACE, IMPORTS, FINALNEWLINE,
  RCS0009, RCS1139 and RCS1142 columns above.
  - The first commit fixes the 18 findings in the lifecycle test area. The second commit runs
    `dotnet format <project>` on the five projects (with master `aa5f140e4`, which includes #5211, merged in) and fixes the
    rest by hand where the fixer left an empty doc comment.
  - Where RCS1139/RCS1142 had generated empty `<summary>` or `<typeparam>` tags, those tags now have real text.
  - After the fix, `dotnet format <project> --verify-no-changes` and
    `dotnet format analyzers <project> --verify-no-changes` both exit 0 for all five projects, and the Release builds of
    Opc.Ua.Server.Tests and Opc.Ua.WotCon.Tests (net10.0) still show 0 warnings.
  - One touched file, `WotAtomicPublicationNativeTests.RetainedInputs.cs`, is also changed by the open #5212. The two
    PRs change different lines (373–383 here, 191 there), so they merge cleanly.
- **Not real: the 42 CA1001, CA1859 and CA2012 findings.** They appeared only in the first `dotnet format` run. That
  run came straight after the `CustomTestTarget=net48` test builds, which left a restore that didn't match the
  default evaluation, so the analyzers worked on a broken semantic model:
  - The messages name `ILogger` without its namespace, meaning the type didn't resolve.
  - They flag interface implementations as "use the concrete return type": `ILogger.CreateLogger` and
    `ILogger.BeginScope` in test loggers, and `IXRegistryProjectionStrategy.CreateResourceFile` in
    `WotRegistryProjection.cs`. Changing those signatures would not compile.

  After a clean `dotnet restore UA.slnx`, `dotnet format analyzers --verify-no-changes` reports 0 diagnostics on all
  five projects, and the Release compiler runs (net10.0 and net48) report none either. No source was changed for
  them.

## Gate 3: lifecycle coverage, `233b3930e` vs master

Both sides ran the same command from the repository root, with the coverlet settings of current master. Before
running the `233b3930e` side, copy current master's `tests/coverlet.runsettings.xml` over that checkout's copy, so
that both sides use the same settings:

```
dotnet build tests/Opc.Ua.Server.Tests -c Release -f net10.0 -p:CustomTestTarget=net10.0 -p:CollectCoverage=true
dotnet test  tests/Opc.Ua.Server.Tests --no-build -c Release -f net10.0 -p:CustomTestTarget=net10.0 -p:CollectCoverage=true \
  --collect:"XPlat Code Coverage" --settings tests/coverlet.runsettings.xml \
  --filter "FullyQualifiedName~Opc.Ua.Server.Tests.NodeManager"
```

This is a scoped comparison of the lifecycle sources. It is not the overall matched CI coverage comparison that
#4931 asks for, which has not been run (see the #4931 text below).

The filter is the NodeManager test namespace. The CI lifecycle shards select from that namespace too
(`server-node-lifecycle` and `server-node-management` in `get-ci-matrix.ps1`).

| Side | Tests | Lines | Branches |
|---|---|---|---|
| `233b3930e` (before #5011) | 2,041 passed, 0 failed (13 m 1 s) | 4,565 / 5,236 = **87.18 %** | 2,007 / 2,545 = **78.86 %** |
| master `567363fad` (+ format commit) | 2,670 passed, 0 failed (5 m 48 s) | 6,999 / 7,805 = **89.67 %** | 3,372 / 4,116 = **81.92 %** |

The scope is `src/Opc.Ua.Server/NodeManager/Lifecycle/*.cs` plus `NodeManagerGeneration.cs`. Lines are
deduplicated per file across partial and compiler-generated classes. Overall, line coverage rose by 2.49 points
and branch coverage by 3.06 points, while the measured area grew by 49 % in lines.

Per file: L = covered/valid lines, B = branch %, Δ in percentage points. "-" means the file doesn't exist on that
side, or has no branches.

| File | Base L | Master L | Δ L | Base B | Master B | Δ B |
|---|---|---|---|---|---|---|
| Lifecycle/AddressSpacePublisher.cs | 41/41 (100 %) | 71/71 (100 %) | 0 | 100 | 96.43 (27/28) | -3.57 |
| Lifecycle/ChangePreparer.cs | 295/362 (81.49 %) | 498/576 (86.46 %) | 4.97 | 76.97 | 77.78 (252/324) | 0.81 |
| Lifecycle/GenerationReclaimer.cs | 292/320 (91.25 %) | 404/433 (93.3 %) | 2.05 | 89.86 | 90.99 (202/222) | 1.13 |
| Lifecycle/GenerationReconciler.cs | 314/360 (87.22 %) | 358/400 (89.5 %) | 2.28 | 83.82 | 85.4 (193/226) | 1.58 |
| Lifecycle/GenerationReconciler.Reconciliation.cs | 160/178 (89.89 %) | 169/178 (94.94 %) | 5.05 | 81.67 | 86.67 (52/60) | 5 |
| Lifecycle/IDynamicNodeManagerBatchHost.cs | 32/32 (100 %) | 97/100 (97 %) | -3 | 100 | 85.29 (29/34) | -14.71 |
| Lifecycle/IDynamicNodeManagerHost.cs | 35/35 (100 %) | 34/34 (100 %) | 0 | 93.75 | 93.75 (30/32) | 0 |
| Lifecycle/INodeManagerCleanupParticipant.cs | - | 45/52 (86.54 %) | - | - | 63.16 (12/19) | - |
| Lifecycle/INodeManagerCleanupRecovery.cs | - | 31/43 (72.09 %) | - | - | 100 (6/6) | - |
| Lifecycle/INodeManagerReadImage.cs | 7/12 (58.33 %) | 7/12 (58.33 %) | 0 | 62.5 | 62.5 (10/16) | 0 |
| Lifecycle/INodeManagerReadinessNotification.cs | 7/7 (100 %) | 27/28 (96.43 %) | -3.57 | 100 | 83.33 (15/18) | -16.67 |
| Lifecycle/IPreparedChanges.cs | 160/167 (95.81 %) | 43/46 (93.48 %) | -2.33 | 82.05 | 72.22 (13/18) | -9.83 |
| Lifecycle/IPreparedNodeManagerBatch.cs | 90/91 (98.9 %) | - | - | 71.43 | - | - |
| Lifecycle/IRequestRouting.cs | 6/6 (100 %) | 6/6 (100 %) | 0 | 75 | 75 (6/8) | 0 |
| Lifecycle/LifecycleChange.cs | 50/55 (90.91 %) | 40/42 (95.24 %) | 4.33 | 70 | 87.5 (21/24) | 17.5 |
| Lifecycle/LifecycleWaitDiagnostics.cs | 19/22 (86.36 %) | 19/22 (86.36 %) | 0 | 78.57 | 78.57 (11/14) | 0 |
| Lifecycle/LifecycleWriter.cs | 214/225 (95.11 %) | 308/328 (93.9 %) | -1.21 | 78.89 | 79.52 (132/166) | 0.63 |
| Lifecycle/NodeIdReservations.cs | - | 86/100 (86 %) | - | - | 75.56 (68/90) | - |
| Lifecycle/NodeManagerAddCommittedException.cs | 7/10 (70 %) | - | - | 40 | - | - |
| Lifecycle/NodeManagerAlreadyRegisteredException.cs | 6/6 (100 %) | 6/6 (100 %) | 0 | - | - | - |
| Lifecycle/NodeManagerCleanupAuthority.cs | - | 7/7 (100 %) | - | - | 100 (4/4) | - |
| Lifecycle/NodeManagerCleanupDeferredException.cs | - | 3/3 (100 %) | - | - | 50 (1/2) | - |
| Lifecycle/NodeManagerCleanupRecovery.cs | - | 542/597 (90.79 %) | - | - | 81.92 (213/260) | - |
| Lifecycle/NodeManagerCleanupResource.cs | - | 12/20 (60 %) | - | - | 42.86 (6/14) | - |
| Lifecycle/NodeManagerLifecycle.cs | 1327/1578 (84.09 %) | 1838/2134 (86.13 %) | 2.04 | 77.59 | 78.51 (862/1098) | 0.92 |
| Lifecycle/NodeManagerLifecycle.Handoff.cs | - | 79/88 (89.77 %) | - | - | 72.22 (26/36) | - |
| Lifecycle/NodeManagerLifecycle.Shutdown.cs | 19/21 (90.48 %) | 19/21 (90.48 %) | 0 | 55.56 | 55.56 (10/18) | 0 |
| Lifecycle/NodeManagerLifecycle.Startup.cs | 78/97 (80.41 %) | 78/97 (80.41 %) | 0 | 52.94 | 52.94 (18/34) | 0 |
| Lifecycle/NodeManagerLifecycleConflictException.cs | - | 4/6 (66.67 %) | - | - | - | - |
| Lifecycle/NodeManagerLifecycleExtensions.cs | 80/84 (95.24 %) | - | - | 84.38 | - | - |
| Lifecycle/NodeManagerPreparedConflictException.cs | 2/8 (25 %) | - | - | - | - | - |
| Lifecycle/NodeManagerReadinessScope.cs | 28/28 (100 %) | 32/32 (100 %) | 0 | 95 | 100 (14/14) | 5 |
| Lifecycle/NodeManagerRegistration.cs | 37/44 (84.09 %) | 60/62 (96.77 %) | 12.68 | 60.87 | 86.84 (33/38) | 25.97 |
| Lifecycle/NodeManagerReloadCommittedException.cs | 10/10 (100 %) | - | - | 60 | - | - |
| Lifecycle/NodeManagerRemovalCommittedException.cs | 5/9 (55.56 %) | - | - | 25 | - | - |
| Lifecycle/NodeManagerRoutingConflictException.cs | 7/11 (63.64 %) | 10/14 (71.43 %) | 7.79 | - | 83.33 (5/6) | - |
| Lifecycle/NodeManagerRoutingTable.cs | 730/786 (92.88 %) | 906/985 (91.98 %) | -0.9 | 86.68 | 86.62 (479/553) | -0.06 |
| Lifecycle/OverrideBrowsePublicationValidator.cs | - | 43/43 (100 %) | - | - | 94.44 (34/36) | - |
| Lifecycle/PreparedAddressSpaceReferences.cs | 51/51 (100 %) | 51/51 (100 %) | 0 | 92.86 | 92.86 (13/14) | 0 |
| NodeManagerGeneration.cs | 456/580 (78.62 %) | 1066/1168 (91.27 %) | 12.65 | 70.99 | 84.06 (575/684) | 13.07 |

### Drops

| File | Drop | What is uncovered on master |
|---|---|---|
| `IDynamicNodeManagerBatchHost.cs` | lines −3.0, branches −14.7 | Lines 113/130/143: the borrow is released when admission fails. This file changed in #5011, #4995 and #5206. |
| `INodeManagerReadinessNotification.cs` | lines −3.6, branches −16.7 | Line 163: legacy `AsyncNodeManagerAdapter` unwrapping to find a readiness initializer. This is a compatibility branch. |
| `IPreparedChanges.cs` | lines −2.3, branches −9.8 | Lines 188/194/219: null guards, and the stock-host branch of `ThrowIfDecisionReservesAddressSpace`. |
| `LifecycleWriter.cs` | lines −1.2 | Lines 598–602 ("lifecycle failed after a durable decision" on a later write), 773–776 (OOM during cleanup) and `IsHeldBy` (454). |
| `NodeManagerRoutingTable.cs` | lines −0.9 | Spread across the file; its coverable lines grew from 786 to 985. |
| `AddressSpacePublisher.cs` | branches −3.6 | One branch at line 81. |

New files with low coverage:

- `NodeManagerCleanupResource.cs`, 60 % / 43 %. Its `Equals`, `GetHashCode` and `==`/`!=` are never called by tests.
- `INodeManagerCleanupRecovery.cs`, 72 %. The uncovered lines are standard exception constructors.
- `NodeManagerLifecycleConflictException.cs` (#5206), 67 %. The parameterless constructor is uncovered.

None of the uncovered lines is on the publish, reconcile or retire paths, which kept or increased their
coverage. The one behaviour path worth a test is `LifecycleWriter`'s post-decision publication failure
(598–602): a later write after `MarkPublicationFailed` must be refused. No test reaches it.

## For #4931 ("Qualification and performance")

Proposed sub-items for the open item "Freeze and qualify the follow-up source". The item itself stays unchecked: it
asks for an overall matched coverage comparison, and this record only has the scoped lifecycle comparison.

```markdown
- [ ] Freeze and qualify the follow-up source on master `567363fad`, which includes #5168, #5169, #5182, #5183 and #5206 ([results](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/perf/results/qualification-2026-11-30.md), PR #5214). Still open: the overall matched CI coverage comparison, and the final net48/net10 managed and non-Windows NativeAOT verdicts on the final revision.
  - Stress, net10.0. Contract + Integration: 45/45 (39 Contract + 6 Integration, the #5011 selection). ChaosTCP seed 5011: 6/6. Subscription conformance stress without LongRunning: 154/154. The stress project has no net48 target.
  - Analyzers: Release builds of Opc.Ua.Types, Opc.Ua.Server and Opc.Ua.WotCon.Server (all TFMs) and Server.Tests/WotCon.Tests (net10.0, net48): 0 warnings.
  - `dotnet format`: all 121 style findings in those five projects are fixed. 0 were in `NodeManager/Lifecycle/` or `NodeManagerGeneration.cs`, and 4 came from #4982/#5011. `dotnet format --verify-no-changes` and `dotnet format analyzers --verify-no-changes` now pass on all five. The first run also showed 42 CA1001/CA1859/CA2012 findings, but they came from a stale net48 restore and are gone after a clean restore.
  - Scoped lifecycle coverage only (not the overall matched comparison), `233b3930e` → master (Opc.Ua.Server.Tests NodeManager namespace, net10.0): lines 87.18 % → 89.67 %, branches 78.86 % → 81.92 %. Lifecycle tests 2,041 → 2,670, all passing. Per-file drops are in guard, compatibility and exception boilerplate. The largest are `IDynamicNodeManagerBatchHost` (branches −14.7) and `INodeManagerReadinessNotification` (branches −16.7).
  - Not run: overall matched CI coverage, Soak, LongRunning stress, net11.0 stress.
```
