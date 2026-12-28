<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Namespace 0 start-up: node table instead of generated builder code

Status: phases 1 to 3 are implemented, see [Implementation](#implementation). The other sections are
the original proposal of 2026-12-26, based on master `4dce71463`; its numbers come from a throwaway
prototype that is not part of the product code.

## Summary

**Recommendation: generate the predefined nodes of namespace 0 as one compact data table, read by a
small shared loader, and keep generated code only where a typed class is needed.**

Today every one of the 7,205 nodes is built by generated C# that runs once. Under the JIT, compiling
that code is the largest single cost of a server start. A table replaces it by a loop that is
compiled once.

| Server with namespace 0 only (medians, code → table) | JIT | ReadyToRun | NativeAOT |
| --- | --- | --- | --- |
| Building namespace 0 | 1,301 → 182 ms | 145 → 66 ms | 38 → 18 ms |
| First session | 2,949 → 1,828 ms | 945 → 747 ms | no measurable change (245 / 250 ms) |
| Methods compiled up to the first session | 23,557 → 16,485 | 3,501 → 3,414 | none |
| Working set | 139 → 123 MB | 117 → 107 MB | 73 → 62 MB |
| Published size | not measured (the prototype carries both variants) | not measured | exe 53.0 → 46.6 MB |

The prototype builds the same address space: all 14,360 dump lines (attributes, references, children,
runtime classes, translation keys) are identical, and so is the address space of a running server,
under the JIT and under NativeAOT.

The change alters no existing public API; it adds one public infrastructure type (decision 3). It mostly helps applications that run under the JIT, which is
the default for a NuGet consumer. It does not reach open62541 (about 55 ms to the first session,
measured 2026-11-25): what remains is host start-up, configuration, certificates and the first
connection.

## Implementation

| Part | Where |
| --- | --- |
| Loader and format | `NodeStateTable` in `src/Opc.Ua.Types/State` (`NodeStateTable.cs`, `NodeStateTable.Format.cs`) |
| Writer | `NodeStateTableWriter.cs` and `NodeStateGenerator.Table.cs` in `tools/Opc.Ua.SourceGeneration.Core/Generators` |
| Option | `GeneratorOptions.NodeStateFormat`; MSBuild `ModelSourceGeneratorNodeStateFormat` for models and `StackSourceGeneratorNodeStateFormat` for namespace 0 |
| Tests | `NodeStateFormatTests` (both formats create the same nodes and have the same public API) and `NodeStateTableTests` (format) |

`Table` is the default for namespace 0 and for all models. `Code` still writes one method for each node.

It differs from the proposal in these points:

- **One record per factory method, for declarations and instances.** The proposal had a table for the
  predefined nodes and left the instance factories for phase 3. A record now holds what the generated
  method did, including the parts that depend on `forInstance`, and the loader interprets it. So
  `Add{Model}`, `CreateInstanceOf*` and the child factories read the same records, and the type and its
  instances cannot drift apart.
- **The generator writes the table from the model**, with the same decisions as the code format. Both
  formats share the methods that decide about children, modelling rules, values and NodeIds.
- **The table stores the common values only**: Booleans, integers, arrays of `LocalizedText`, `Argument`
  and `EnumValueType`. Every other value stays generated code, in a method of its own. The table holds
  no UA binary, so the loader needs neither a decoder nor the encodeable factory.
- **A child finds its typed property by browse name.** If a subtype declares another child with the same
  browse name text, the generated table class stores the child instead (`SetChild`). Namespace 0 has no
  such child.
- **There is no text dump of the table.** To debug a model, switch it to `Code`.

Measured with the implementation, both formats built from the same source, namespace 0 only, medians of
9 alternating pairs on an otherwise quiet machine (median load 8 to 16 %):

| | Code | Table | Paired saving (median, range) |
| --- | --- | --- | --- |
| JIT, first session | 3,702 ms | 2,184 ms | 1,451 ms (1,180 to 2,260), faster in 9 of 9 |
| ReadyToRun, first session | 1,121 ms | 1,040 ms | 7 ms (−75 to 178), faster in 5 of 9: noise |
| NativeAOT, first session | 331 ms | 323 ms | 4 ms (−67 to 73), faster in 5 of 9: noise |
| Working set JIT / ReadyToRun / NativeAOT | 139 / 117 / 72 MB | 123 / 107 / 60 MB | 16 / 10 / 12 MB, 9 of 9 each |
| Private memory JIT / ReadyToRun / NativeAOT | 58 / 46 / 31 MB | 56 / 44 / 35 MB | 2 / 2 / −4 MB |
| NativeAOT executable | 53.0 MB | 38.8 MB | 14.2 MB |
| `Opc.Ua.Core.Types.dll` | 12.7 MB | 8.9 MB | 3.7 MB |

The absolute times are higher than those of the prototype for both formats, so compare within a table
only. NativeAOT needs 4 MB more private memory because texts that were literals in the executable are
now strings on the heap.

Creating an instance at run time is slower once compiled, because records are interpreted (two runs,
on a loaded machine):

| | Code | Table |
| --- | --- | --- |
| `FileType` (20 nodes) | 10 µs, 24.7 KB | 13 µs, 26.2 KB |
| `ExclusiveLimitAlarmType` (38 nodes) | 20 µs, 47.4 KB | 25–28 µs, 51.0 KB |
| `SessionDiagnosticsObjectType` (56 nodes) | 39–40 µs, 65.4 KB | 46–49 µs, 74.0 KB |
| `AddOpcUa`, first call in the process | 2,063–2,121 ms | 335–359 ms |

Open: a test that loads a stored table of a released version, once a version with this format is
released.

## What is measured and what is estimated

- **Measured**: everything in the tables of "Baseline", "Prototype results" and "Equivalence".
- **Estimated**: every statement about an option that was not built, and all effort figures. These
  are marked "estimate".
- **Setup**: `perf/SmallFootprint/SmallServer`, net10.0 Release, Windows 11, binaries in a short path,
  warm PKI, open62541 client as the probe. The runner polls the listening port before it connects, so
  the 2 s Windows delay for a refused loopback connect is not included. Code and table variants
  alternate, with the order reversed every round.
- **Machine load**: other sessions used the machine. Each start waited for total CPU load below 25 %
  (for at most 90 s, or 400 s for the JIT pairs).
  The runs in this document had a median load of 17–24 %. Earlier runs on a loaded machine (40–90 %)
  showed the same direction with larger absolute times and are not used, except where noted.
- **Phase times** come from temporary marks in the server. The listener opens *before* the address
  space is built, so "listener open" does not show the namespace 0 cost; "first session" does.
  The phases do not add up to the first session: the rest is the client's connection and the server's first use of the session code.

## Today

`NodeStateGenerator` writes `Opc.Ua.NodeStates.ex.g.cs` into `Opc.Ua.Core.Types`: 25 MB of source,
383,900 lines, 8,509 `Create*` methods and 461 `CreateInstanceOf*` methods. `AddOpcUa(context)` is a
list of 1,573 blocks, each of which creates one root node and its children.

`ServerNodeManager` is the only product code that calls it for namespace 0. It uses a `NodeSource`
factory (PR 5292), then adds the optional children the SDK implements. After that the node manager
registers types and nodes, runs its configuration steps, and adds the reverse references.

The same `Create*` methods have a second use. With `forInstance: true` they build the children of an
instance that is created at run time (`CreateInstanceOf*`, `AddX(context)`, optional children). The
typed state classes call 456 `CreateInstanceOf*` and 439 `Create*` methods. Companion models use the
same generator: `src` holds 54 projects that reference it. The client does not build namespace 0.

Until 1.5.378, namespace 0 was loaded from an embedded binary resource (`Opc.Ua.PredefinedNodes.uanodes`,
1.0 MB). PR 3534 replaced it with generated code for 2.0. `docs/Performance.md` records what that cost:
server ready in 704 ms with 1.5.378 against 2,540–2,678 ms with 2.0.x. The proposal goes back to data,
but keeps what the generated code brought: typed node classes, no reflection, trimming and AOT support.

## Baseline

| Phase (ms, medians) | JIT | ReadyToRun | NativeAOT |
| --- | --- | --- | --- |
| Process start to host started | 171 | 127 | 31 |
| Configuration | 254 | 195 | 100 |
| Certificates (existing, 5) | 85 | 61 | 25 |
| Server start until node managers | 215 | 99 | 12 |
| **Build namespace 0** | **1,301** | **145** | **38** |
| Load rest, register, configure, reverse refs | 151 | 79 | 22 |
| Other server start | 303 | 121 | 5 |
| First session reached | 2,949 | 945 | 245 |

Observations:

- Under the JIT, 10,714 of the 23,557 methods compiled up to the first session belong to the
  namespace 0 build. They hold 2.8 MB of IL. More than 90 % of the phase is JIT time.
- Once compiled, building all nodes takes 20–30 ms with code and with a table. The work itself is
  not the problem; compiling it is.
- The build allocates 11.3 MB with code and 12.1 MB with the table. The difference is short-lived
  (strings, value decoding).
- Even ReadyToRun compiles about 650 methods in this phase, probably generic instantiations
  over types of other assemblies (not analysed).
- NativeAOT has nothing to compile, but pages in 15 MB of code that runs once.
- With an empty PKI, creating the five certificates adds roughly 300–500 ms (3 pairs on a loaded
  machine, so indicative only). That is independent of this proposal.

## Options

| | A. Data table + shared loader | B. Fewer, shared builder helpers | C. Lazy materialization | D. Defer type nodes | E. ReadyToRun packages |
| --- | --- | --- | --- | --- | --- |
| JIT gain | 86 % of the phase (measured) | 30–60 % (estimate): IL shrinks but still grows with the node count | up to 100 % (estimate) | about 60–70 % (estimate) | about 90 % (measured as the ReadyToRun build) |
| ReadyToRun gain | 55 % of the phase (measured) | small (estimate) | high (estimate) | medium (estimate) | none |
| NativeAOT gain | 50 % of the phase, −6.4 MB exe (measured) | −3 to −5 MB (estimate) | time only, unless combined with A | time only | none |
| Trimming / AOT | safe: `new` per class in a switch, no reflection | safe | safe | safe | not relevant |
| Read / browse cost | unchanged: same objects | unchanged | first access pays, plus a check on every lookup | first type access pays | unchanged |
| Memory | −10 to −15 MB working set | small gain (estimate) | −10 to −20 MB more (estimate) | part of C | larger files, −22 MB working set against the JIT (measured) |
| Public API | one new infrastructure type | none | large: `PredefinedNodes`, `Find`, type tree and hooks expect nodes to exist | medium: ordering of hooks and type registration | none |
| Companion models | same generator option; needs a versioned format | automatic on regeneration | every node manager is affected | partly | every package must be built per runtime |
| Debugging | no code to step through; needs a dump tool | unchanged | harder: nodes appear on demand | harder | unchanged |
| Effort (estimate) | medium | medium | very high | high | low to medium, but permanent size cost |

**B** treats the symptom. A call per node with all attributes as arguments still needs IL per node,
and the JIT cost follows the IL.

**C** and **D** have the best theoretical result, but they change when nodes exist. Node managers walk
`PredefinedNodes`, add references to type nodes, and resolve type definitions and `HasSubtype` chains
at start-up. With the table, the build costs 20–65 ms outside of the JIT, so most of what laziness could
save is already gone. A table is also the format a lazy loader would need, so A does not block C.

**E** removes JIT cost for the whole stack, not only namespace 0, and is complementary. The cost is
file size: `Opc.Ua.Core.Types.dll` grows from 13.6 to 31.3 MB, and ReadyToRun code is specific to one
architecture. Applications can already choose it when they publish.

**A as a hybrid** is the recommendation: a table for the nodes, generated typed classes for behaviour,
and generated code for the few things a table cannot express.

## Proposed design

### Parts

1. **Table** — emitted by the generator as a `u8` string literal in the generated file. The compiler
   stores it as static data in the assembly, so it is read in place without a copy. A source generator
   cannot add embedded resources; `ResourceGenerator` already uses the same technique. The bytes are
   limited to 7-bit values so that the literal is valid UTF-8. For language versions below 11 the
   generator falls back to a byte array, as it does today (`UseUtf8StringLiterals`).
2. **Activator** — a generated `switch` from class index to `new XState(parent)`: 377 classes for
   namespace 0. It keeps the classes visible to the trimmer and needs no reflection.
3. **Loader** — one shared, internal reader in `Opc.Ua.Types`, about 400 lines in the prototype.
4. **Entry point** — `AddOpcUa(this NodeStateCollection, ISystemContext)` keeps its signature. Its body
   becomes one call to the loader. `NodeSource`, `ServerNodeManager` and all hooks stay as they are.

### Table content

- A header with a format version and the model's namespaces, and a string table.
- One record per node, in depth-first order: class index, field mask, and only the fields that differ
  from a new instance of the class. The generator knows these defaults from the class it generates.
- Child relation: whether the child fills a typed property of the parent or is a generic child.
- Explicit references: 1,523 in namespace 0.

Namespace 0 takes 892 KB (140 KB with Brotli). Compression is not worth it at run time: it would cost
time and memory to save file size only.

### Findings the real implementation must respect

The prototype first produced differences in these places. Each one is a required test case.

- **Translation keys.** `LocalizedText` carries a `TranslationInfo` that the UA binary encoding drops.
  That covers display names, descriptions, enum and structure fields, and method arguments. These
  texts need their own encoding. 2,073 of the 7,205 display name keys follow from the symbolic path and are
  not stored.
- **Type id of wrapped structures.** Decoded `ExtensionObject` values carry the binary encoding id,
  while generated code uses the data type id. The table stores which form is meant.
- **No dependency on the encodeable factory.** The first prototype decoded structure values through the
  factory of the server context. That failed for types that are not registered (`UserIdentityToken`),
  and 39 server tests that use a context with a bare factory failed as well. Generated code has no such
  dependency, so the loader must not have one: a second generated switch constructs the structure, which
  then decodes its own body.
- **Enum values** are `Int32` on the wire but keep their enum type in memory.

In short: do not store values as UA binary where the generator knows the type.

### What stays code

`CreateInstanceOf*`, `AddX(context)` and the typed `Initialize` paths stay generated code in phase 1.
They are compiled only when used. The unused root `Create*` methods can be dropped, as the AOT
prototype shows: generated node code shrinks from 15.5 to 9.1 MB. The remaining 9.1 MB is the upper
bound for phase 3.

### Companion models

Companion models use the same generator and would use the same loader. The gain follows the node count.
Three rules matter:

- The table is versioned. A newer `Opc.Ua.Types` must read tables from companion packages that were
  built with an older generator.
- Namespace indexes are resolved from the table's namespace list at load time.
- Generated code is the fallback: an option such as `NodeStateFormat = Table | Code` allows a model to
  stay on code, for example for debugging.

### Debugging

A table cannot be stepped through. To make up for it: write a comment listing or a separate text dump
of the table next to the generated file (as an option), name the node and offset in loader errors, and
keep the code format available.

## Prototype results

| JIT, 7 pairs | Code | Table | Paired saving (median, range) |
| --- | --- | --- | --- |
| Build namespace 0 | 1,301 ms | 182 ms | 1,097 ms (1,045 to 1,609) |
| First session | 2,949 ms | 1,828 ms | 1,032 ms (750 to 1,607), faster in 7 of 7 |
| JIT time up to the first session | 2,479 ms | 1,433 ms | |
| CPU time up to the first session | 2,797 ms | 1,812 ms | |
| Methods compiled | 23,557 | 16,485 | |
| Working set | 138.6 MB | 123.4 MB | |

About 60 ms of the JIT saving comes back in the later "configure" phase (41 → 100 ms): it is the first
to use instance factories that the build used to compile. The table loader itself still compiles 3,147
methods. Most are probably constructors and generic instantiations of the 377 node classes; they were not
broken down.

| ReadyToRun, 9 pairs | Code | Table | Paired saving (median, range) |
| --- | --- | --- | --- |
| Build namespace 0 | 145 ms | 66 ms | 78 ms (55 to 113) |
| First session | 945 ms | 747 ms | 123 ms (−300 to 272), faster in 7 of 9 |
| CPU time up to the first session | 922 ms | 812 ms | |
| Working set | 116.8 MB | 107.0 MB | |

| NativeAOT, 9 pairs | Code | Table | Paired saving (median, range) |
| --- | --- | --- | --- |
| Build namespace 0 | 38 ms | 18 ms | 19 ms (13 to 35) |
| First session | 245 ms | 250 ms | 0 ms (−57 to 49), faster in 5 of 9 |
| Working set | 72.8 MB | 61.5 MB | |
| Executable | 53.0 MB | 46.6 MB | |

For ReadyToRun, only the 78 ms of the build phase can be attributed to the table; the rest of the
first-session difference is noise. For NativeAOT the 19 ms saving is real in the phase but too small to
show in the time to the first session. Size and working set are the gains there.

Limits of the prototype: the table was written by a tool that builds the nodes with today's code, not
by the generator. Only namespace 0, net10.0 and Windows were tested. Private memory hardly changes;
the working set gain is mostly code pages. Read and browse throughput was not measured: the objects are
identical, so no change is expected.

**Tests.** `Opc.Ua.Server.Tests` on net10.0, with the table active: 12,940 passed, 0 failed, 14 skipped. The
same suite with today's code had 2 failures on the busy machine
(`GrantChangesDuringConcurrentQueueAndPublishDiscardOlderValues`, `SubscriptionExpiresAfterItsLifetimeAsync`);
both passed in the table run, so they look like timing-dependent tests. No other test project and no CTT
run was done.

The timings, the working set and the AOT executable were measured with the revision before the factory fix
described under "Findings". The final table is 1 % smaller and compiles about the same number of methods, so they
were not repeated. The NativeAOT dump comparison is from that revision too; the JIT comparison and the
tests are from the final one.

## Equivalence

- **Built nodes**: a dump prints every public property, reference and child of every node through
  reflection. 14,360 lines each, byte-identical.
- **Running server**: the same dump of `ServerNodeManager.PredefinedNodes` after start-up, 16,389 lines,
  JIT and NativeAOT. Runtime-assigned node ids, event ids and times were normalised and references
  sorted, because two runs of *today's* code differ in those too. After that there are 0 differences
  between code and table. Under NativeAOT, trimming hides some properties from the dump, so the JIT
  comparison is the stronger proof.

## Risks

| Risk | Answer |
| --- | --- |
| The table and the instance code drift apart | One model in the generator feeds both. The equivalence dump becomes a unit test that builds each model in both formats. |
| Format change breaks older companion packages | Format version, plus a test that loads a stored table of every released version. |
| Subtle behaviour differences | The dump test, the existing server tests and a CTT run before the default changes. |
| net48 and netstandard | The loader needs only spans and `System.Memory`. Not tested in the prototype. |
| Large literal slows the compiler or IDE | 1.7 MB of source replaces most of 25 MB; expected to be better (estimate). |
| Reviewers cannot read the change of a table | Generated files are not checked in; the text dump covers the rest. |

## Decisions

1. **Go ahead with the table?** Recommended. The gain is large under the JIT, moderate under
   ReadyToRun, and mainly size under NativeAOT.
2. **All models or namespace 0 first?** Recommended: namespace 0 first behind the generator option, then
   the companion models in the repository. Both share the loader.
3. **Where does the loader live, and is it public?** Generated code in other assemblies must call it, so
   it must be public. Recommended: `Opc.Ua.Types`, marked as infrastructure (`EditorBrowsable(Never)`).
   That is a small addition to the public API surface.
4. **Phase 3 (instances from the table)?** Recommended: decide after phase 2. It mainly saves size, and
   it has the highest risk, because instance creation has more rules than loading.
5. **ReadyToRun packages?** A separate decision. Worth documenting for applications in any case.

## Plan

Effort figures are estimates for a developer, including tests.

| Phase | Content | Done when | Effort |
| --- | --- | --- | --- |
| 1. Format and loader | Writer in the generator, loader in `Opc.Ua.Types`, option `NodeStateFormat`, default `Code`. Equivalence dump as a unit test. | Namespace 0 is identical in both formats on every supported target framework | 1–2 weeks |
| 2. Switch the default | Table as default for namespace 0, then for the companion models. Unused root factories are no longer emitted. Update `docs/Performance.md`. | Server tests and CTT show no new failures; start-up numbers confirmed | about 1 week |
| 3. Instances from the table (optional) | `CreateInstanceOf*` and `AddX` become one-line calls into the loader. The table marks children that exist only on the type or only on the instance, and carries the instance id overrides. | Instance dumps identical; generated node code nearly gone | 2–3 weeks |
| 4. Next start-up costs (separate) | Configuration, server host start-up and the first connection are then the largest parts. | | open |

## Reproducing

Publish `perf/SmallFootprint/SmallServer` twice, with
`-p:StackSourceGeneratorNodeStateFormat=Code` and `=Table`, and start both alternately as described in
[perf/SmallFootprint](../perf/SmallFootprint/README.md). `NodeStateFormatTests` compares the nodes of
both formats.
