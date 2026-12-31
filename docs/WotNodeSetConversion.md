<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# WoT / NodeSet conversion

For command-line export, see the [.NET 10 global tool](WotExportTool.md).

`Opc.Ua.Wot.WotNodeSetConverter` converts OPC UA NodeSet2 documents to
WoT Thing Models / Thing Descriptions and materializes WoT documents back
to NodeSet2. The converter preserves a byte-exact `uav:nodeSet` envelope
when requested, uses the structured `uav:nodes` projection when the
readable vocabulary is not complete, and otherwise synthesizes NodeSet2
from the readable WoT terms.

For SDK callers, `ToNodeSetWithResolversAsync` converts a complete
`WotDocumentSet` with caller-supplied thing/schema resolution while preserving
set-local precedence. It performs no transport I/O itself.

See [Conversion providers](#conversion-providers) for resolver ownership and
DataType declaration inputs, and [WoT bindings](WotBindings.md) for binding
authoring and runtime integration.

## Contents

- [Conversion providers](#conversion-providers)
  - [Shared WoT and OpenUSD test corpus](#shared-wot-and-openusd-test-corpus)
  - [DataType declaration inputs](#datatype-declaration-inputs)
- [Which specification revision this tracks](#which-specification-revision-this-tracks)
- [Importable output](#importable-output)
  - [Modelling rules and the two placeholder identifiers](#modelling-rules-and-the-two-placeholder-identifiers)
- [WoT to NodeSet defaults](#wot-to-nodeset-defaults)
- [Portable identity and preservation semantics](#portable-identity-and-preservation-semantics)
  - [Verified linked document sets](#verified-linked-document-sets)
  - [Generated document-set limits](#generated-document-set-limits)
  - [Generated NodeIds follow Annex G.1](#generated-nodeids-follow-annex-g1)
  - [Preservation digests, equality and size](#preservation-digests-equality-and-size)
  - [Unmapped reference vocabulary is residue](#unmapped-reference-vocabulary-is-residue)
  - [Condition events derive from their ConditionType](#condition-events-derive-from-their-conditiontype)
  - [Event fields come from the type, not only from the document](#event-fields-come-from-the-type-not-only-from-the-document)
  - [Resolving a stated selection needs the asynchronous conversion](#resolving-a-stated-selection-needs-the-asynchronous-conversion)
- [DataType definitions (Section 6.11)](#datatype-definitions-section-611)
- [Model and platform vocabulary (Section 6)](#model-and-platform-vocabulary-section-6)
- [Conformance claims and strict mode (Sections 4.1, 6.1, 6.6 and 11)](#conformance-claims-and-strict-mode-sections-41-61-66-and-11)
  - [Authoring a claim and processing one are different acts](#authoring-a-claim-and-processing-one-are-different-acts)
  - [The `uav:nodes` record grammar is not vocabulary](#the-uavnodes-record-grammar-is-not-vocabulary)
  - [Generated documents state the revision they were generated against](#generated-documents-state-the-revision-they-were-generated-against)
  - [NodeClass and ReferenceType vocabulary](#nodeclass-and-referencetype-vocabulary)
- [Engineering units, ranges and scaling (Sections 6.4 and 6.4.1)](#engineering-units-ranges-and-scaling-sections-64-and-641)
- [Localized text (Section 9.1.1)](#localized-text-section-911)
- [ValueRank and ArrayDimensions (Sections 7 and 9.1)](#valuerank-and-arraydimensions-sections-7-and-91)
- [Method arguments (Section 9.1)](#method-arguments-section-91)
- [ReferenceTypes and relations (Sections 5.1.2, 5.3 and 6.2)](#referencetypes-and-relations-sections-512-53-and-62)
  - [`uav:componentOf` and its `ua:ComponentOf` alias](#uavcomponentof-and-its-uacomponentof-alias)
  - [Projection documents and the OPC 10100-1 v1.02 asset surface](#projection-documents-and-the-opc-10100-1-v102-asset-surface)

## Conversion providers

`WotNodeSetConverter` converts a document to a NodeSet2 model. It resolves
declarations from the captured sibling documents of the Thing before any
loaded type. Callers supply the exact original bytes and the contextual
declarations; the converter does not perform a fresh default lookup or use an
arbitrary Web resolver.
See [type binding](WotBindings.md#resolving-a-type-binding-the-local-context).

An embedded `uav:nodeSet` needs no external model fetch. Required models absent
from both the converted document and the caller's resolver remain diagnostics.
These conversion contracts do not establish Full-profile or full JSON Schema
conformance.

### Shared WoT and OpenUSD test corpus

The `WOT-BINDING-COMMON` handoff uses the frozen
[`WOT-CONTEXT-FIXTURE` corpus](../tests/Opc.Ua.Types.Tests/Wot/Assets/wot-metaverse-boundary-vectors.json).
Consumers share `tests\Common\WotSpecVectors.cs` and embed the same asset under
the logical name `wot-metaverse-boundary-vectors.json`. Call
`MetaverseBoundaryEdition(revision, sha256, edition)` with revision `1.0.0` and
SHA-256 `308b24ff894086c2fe9157f91c753584d5458fc0cc4d12186549aced74d8db76`.
Select `wot-current` for the authored managed inputs or
`openusd-binding-normative` for the separate OpenUSD Binding edition.
The loader rejects an unknown revision, hash or edition instead of substituting
another entry. The `received` and `parentReceived` strings represent exact
UTF-8 bytes after decoding the JSON string. Do not reserialize them, remove
whitespace or strip a BOM before checking a source pin.

The Binding edition entry is provenance metadata, not runtime admission.
One of its historical source digests could not be reproduced: the Git blob
`74d66f6efafce96e05deb0425bf671a8c1a7582e` for `cloudevents/extensions/opcua.md`
at `6ac67d40c38e63621d32f29c9f1a0d69c2d583da` hashes to
`62d5c3871177f9a4152c2005af212d273e9de39e2e5a0df9b54cd86246d21e86`, not to the
recorded `1e6df1cde4c49086522bb311944f77e666e238aef2d9d2bf6ce57e8ef6e73977`.
The original corpus is unchanged. Do not use that entry as verified source-byte
evidence until the discrepancy is reconciled.

`WotMetaverseBoundaryContractTests` provides only these managed observations:

| Authored observation | Executable scope |
|---|---|
| WoT Connectivity [`CTT-WOTC-VERSION-102`][wot-captured-floor-ctt] expected 3-5, 7, 10 and 13 (admission only); [`CTT-WOTC-VERSION-103`][wot-captured-source-ctt] expected 4-5 (exact source and diagnostics only) | `CapturedSourceUsesExactPin` checks the supplied identity, profile, line, floor and original bytes against the frozen capture. `RawReplayDoesNotWaiveCapturedCompatibility` and `RawReplayRejectsAReplacementAndChangedBytes` check exact replay, rejection of a same-digest replacement and the separate compatibility gate. These checks do not acquire a snapshot, query providers, or run `Refresh`. |
| WoT ModelMapping [`CTT-WOTB-CORRESPONDENCE-001`][wot-c8-declaration] expected 1 (direct affordance only) | `AdmittedSourceVerifiesOnlyItsAuthorizedDeclaration` verifies the original occurrence and parent pins and resolves the encoded pointer to the authorized declaration. A same-typed sibling assignment does not verify. |
| WoT Projection [`CTT-WOTB-VALIDATION-035`][wot-c8-source-pin] expected 1-3 | `ImportedProjectionRequiresExactBytesAndRetainsOrigin` resolves the selected property from the exact authored source bytes and rejects a whitespace-only change with a diagnostic identifying that source. It does not test the parsed-only case. |
| WoT Projection [`CTT-WOTP-MERGE-002`][wot-c8-source-origin] (partial resolver observations) | `ImportedProjectionRequiresExactBytesAndRetainsOrigin` uses a current plan against the frozen source. The source's retired provenance is not interpreted as `wot:resolvedFrom`: the import identifies the captured property and the local property has no upstream origin. `WotProjectionOriginTests` exercises the current provenance vocabulary. |
| Managed source schema, no CTT credit | `SourceSchemaUsesItsOwnTypedAnnotations` observes the scalar `UInt16` and source-context BrowseName; a detached schema is rejected. It does not verify declaration correspondence or author native annotations. |

The remaining vectors do not by themselves prove live selection, native
capture acquisition, captured Projection, or plan-local composition.
Generated publication records,
native and AOT execution, and the OpenUSD Binding B-W7 adapter, publisher,
application receipt, consumer and MQTT5/Stage paths are also unassessed. No
complete CTT case or conformance unit is claimed.

[wot-c8-source-pin]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Projections/ctt-tests.md#ctt-wotb-validation-035
[wot-c8-source-origin]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Projections/ctt-tests.md#ctt-wotp-merge-002
[wot-c8-declaration]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-ModelMapping/ctt-tests.md#ctt-wotb-correspondence-001

### Captured source admission

An `IWotThingResolver` can use `WotResolverResult.AdmitCapturedIncrementalThing`
or `WotResolverResult.AdmitCapturedSemVerThing` to check an acquired result.
Both require the exact binding, trusted publication facts, and original bytes.
They verify that the source, Thing identifier, and exact revision match and
check both SHA-256 digests before deciding compatibility. A failure is terminal;
the check never looks up an alternate version.

The Incremental check applies the required line and optional numeric floor.
The SemVer check applies the effective precedence floor and caps TD targets at
the floor's major version, including prereleases of the next major. It does not
cap TM targets and does not apply the live-selection `AllowPrerelease` option.
The caller can explicitly reject prerelease captures.

The caller still verifies the manifest, derives occurrence requirements, and
establishes publication authority. Capture admission does not resolve a channel,
validate the document, or re-fetch an independently admitted resolved Thing
Description. The scoped tests do not run the live Refresh procedure:

| Authored case | Exact CU selectors | Scoped checks |
|---|---|---|
| [`CTT-WOTC-VERSION-102`][wot-captured-floor-ctt] | `WOTC-VersionLifecycle`, `WOTC-DependencySnapshots`, `WOTC-Refresh` | Expected 3: `CapturedSemVerUsesEffectiveFloorAndOnlyCapsTd` checks the floor and TD cap, including next-major prereleases. Expected 11: `RejectsMalformedOrGeneratedSemVerFloor` checks malformed floor values, not occurrence grammar. |
| [`CTT-WOTC-VERSION-103`][wot-captured-source-ctt] | `WOTC-Refresh`, `WOTC-DependencySnapshots` | Expected 4–5: `RejectsUnverifiedSemVerCaptureWithoutSubstitution` and `CapturedPrereleaseFollowsPrecedenceAndExplicitCallerAcceptance` check exact identity, digest and caller acceptance. |

[wot-captured-floor-ctt]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#ctt-wotc-version-102
[wot-captured-source-ctt]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#ctt-wotc-version-103

### Raw exact replay

`WotResolverResult.AdmitRawExactReplay` is a separate, byte-only check. Supply
the caller's source-scoped `WotRawReplayPin` (exact Version, SHA-256 digest, or
both), the independently authenticated source revision and digest, the acquired
bytes, and the authorization decision for that revision. If both retained pin
fields are present, both must match. Replay uses no provider and cannot silently
substitute another revision or source.

Replay does not parse the document, infer a version profile, or apply a floor,
line, cap, or prerelease requirement. A successful replay result does not waive
any of the separate capture checks. The Types tests
`ExactReplayDoesNotWaiveCapturedIncrementalAcceptance` and
`ExactReplayDoesNotWaiveCapturedSemVerCap` address the replay/acceptance
distinctions in [`CTT-WOTC-VERSION-102`][wot-captured-floor-ctt] (expected
results 7, 10 and 13 as applicable) and
[`CTT-WOTC-VERSION-103`][wot-captured-source-ctt] (expected result 4), not live
retrieval, Refresh, or service authorization.

`WotProjectionResolver.ResolveCapturedCompositionAsync` binds `wot:sourceName`
and `wot:sourceProperty` against `wot:projects`. It takes caller-authorized
captured TDs with original document locations, authenticated publication facts,
and exact bytes. It checks each manifest pin and the matching Incremental or
SemVer requirements before resolving direct read-only HTTP(S) scalar member
bindings. It does not retrieve sources or forms. Contributing captures retain
their original property pointers and verified source links. A selected nested
TD plan may enumerate exact captured scalar properties through one plan layer.
The resolver verifies all of that plan's selections and declared pins before
binding the outer members, and retains the contributing nested plan's links
even when the outer plan does not bind every selected property.

A contributing scalar TD may carry simple `wot:resolvedSource` links. Relative
links use the containing document's acquired location, not its runtime `base`.
An independent exact retained revision and `AuthorizeRetainedPinVerification`
are required to verify each inherited link. The bounded path does not admit
additional link facts, deeper inherited closure, local composition or repeats.

### DataType declaration inputs

Stored definitions can be referenced by graph identity, qualified name, or
portable NodeId. Lookup uses the carrying element's original context. Graph
identities need not resemble document locations; ambiguous owners fail.
`uav:dataTypeDefinition`, `uav:fieldDataTypeDefinition`, typed links, and
`uav:dataTypeSubtypeOf` contribute dependencies. Recursive fields are legal;
inheritance cycles are not. An acyclic base/derived pair in one document does
not create a cycle between documents.
Opaque metadata and literal instance values are not definition indexes.

`IWotCapturedDataTypeDefinitions` on the captured Thing resolver supplies
complete `WotDataTypeDefinitionSource` values through `DataTypeDefinitions`.
`IWotDataTypeDefinitionResolver.ResolveDataTypeDefinitionsAsync` resolves
definitions on demand. Resolvers own the documents they return; the converter
does not dispose borrowed documents and does not retain them after conversion.

Generated NodeSets declare the namespaces their Nodes own; merely referring to
a namespace does not claim it.

## Which specification revision this tracks

This implementation tracks **WoT Binding revision 1.1**, exposed by
`Opc.Ua.Wot.WotBindingConformance.CurrentRevision`. It determines the accepted
`uav:bindingVersion` values, versioned artifact base
`http://opcfoundation.org/UA/WoT-Binding/v1.1/`, and Section 11 name set.

The `uav` prefix binds to `http://opcfoundation.org/UA/WoT-Binding/`. The
reader matches compact `uav:` names without resolving the prefix's IRI, in
both permissive and strict mode.

Specification fixtures under `tests/Opc.Ua.Types.Tests/Wot/Assets` record
their source revisions and hashes in `spec-examples.manifest.json`.
See [How this is checked](WotBindings.md#how-this-is-checked) for validation
and regeneration.

## Importable output

A NodeSet2 document must declare names such as `HasComponent` or `Double`
in its `<Aliases>` table when using them as NodeIds. An undeclared name
causes `BadNodeIdInvalid` during import.

Both conversion directions complete missing standard aliases before returning
the NodeSet. Existing declarations are retained; added aliases are sorted
ordinally. Undeclared vendor aliases remain errors. Completion is idempotent:
a preserved document with complete aliases needs no changes.

`NodeSetComparer.CompareEquivalent` resolves each document's declared aliases
first, then uses `NodeSetComparisonOptions.AliasResolver` if supplied.
The default comparer does not equate an undeclared name with a numeric NodeId.
WoT conversion supplies its standard-alias resolver for the completeness check.
The registry imports converted output through `UANodeSet.Read` and `Import`.

### Modelling rules and the two placeholder identifiers

OPC 10000-5 assigns `OptionalPlaceholder` the identifier `11508` and
`MandatoryPlaceholder` the identifier `11510`; `11509` is not a
ModellingRule Object at all. The four rules therefore map as:

| `uav:modellingRule` | NodeId |
| --- | --- |
| `Mandatory` | `i=78` |
| `Optional` | `i=80` |
| `OptionalPlaceholder` | `i=11508` |
| `MandatoryPlaceholder` | `i=11510` |

Both conversion directions derive these identifiers from one pair of constants,
so a round trip preserves the modelling rule it started with.

Generated Thing Models also list affordances with `Optional`,
`OptionalPlaceholder`, or `MandatoryPlaceholder` modelling rules in the
top-level `tm:optional` array.
The entries are JSON Pointers to the emitted affordance names, with `/` and
`~` escaped according to RFC 6901. `Mandatory` members and members without a
modelling rule are not added. Thing Descriptions do not receive this array.

When a projected type property or action has no supported modelling rule,
the exporter reports `UnruledTypeAffordance`. It keeps the affordance and
does not infer an optional rule from that member. Check the effective
declaration, including inherited rules, before using the Thing Model as an
instance contract. A missing rule can describe a type-associated node rather
than an instance declaration.

`tm:optional` lets standard W3C Thing Model processors recognize optional
interactions. It does not replace `uav:modellingRule` or implement UA
placeholder expansion. The UA annotation retains the distinction between an
optional declaration and a placeholder template. Lists derived from these
annotations do not add preservation residue when converted back to NodeSet2;
authored lists that differ from the derived list remain preserved as residue.

## WoT to NodeSet defaults

The table below lists the defaults the current WoT-to-NodeSet
materializer applies when the WoT input lacks information needed for a
NodeSet2 projection. Rows marked **Fails** emit an error diagnostic and
`ToNodeSet` throws. Rows marked **Default** substitute the listed value;
warnings or informational diagnostics are noted where the code emits
them.

| Missing WoT input | Behaviour | Materialized value |
|---|---|---|
| Convertible content: no `uav:nodeSet`, no `uav:nodes`, and neither a Thing Model nor a Thing Description kind | **Fails** | `NoConvertibleContent` error; no NodeSet is returned. |
| Model namespace: root `uav:id` has no `nsu=<NamespaceUri>;...` part and document `id` is absent | **Default** | `NamespaceUris = ["urn:opcua:wot:synthesized"]` and `Models[0].ModelUri = "urn:opcua:wot:synthesized"`. This is intentionally synthetic and should be replaced by an authored namespace in portable documents. |
| Root local name: root `uav:browseName` is absent | **Default** | Sanitized `title` (letters, digits, `_`, `-`) when non-empty; otherwise `Thing`. |
| Root `uav:id` | **Default** | Deterministic NodeId by Annex G.1: `ns=1;s=/nsu=<escaped model NamespaceUri>;<rootLocal>`, and an informational `GeneratedNodeId` diagnostic. |
| Root `uav:browseName` | **Default** | `1:<rootLocal>`. |
| Root `title` | **Default** | Root `DisplayName` becomes `<rootLocal>`. |
| Thing Model root event annotation `uav:eventType` | **Default** | Root is a non-abstract `UAObjectType` with inverse `HasSubtype` to `BaseObjectType` (`i=58`). If the event annotation is present, the default supertype is `BaseEventType` (`i=2041`). |
| Thing Description root type information | **Default** / **Bound** / **Fails** | Absent: a `UAObject` with `HasTypeDefinition` to `BaseObjectType` (`i=58`). A `ua:HasTypeDefinition` link or recognized compact `@type` name binds an existing type. Unresolved bindings fail with `UnresolvedTypeBinding`; conflicting, ambiguous or wrong-NodeClass bindings fail with `AmbiguousTypeBinding`. Other `@type` annotations remain residue. See [type-binding resolution](WotBindings.md#resolving-a-type-binding-the-local-context) for context and precedence. |
| Root `description` | **Default** | No `Description` field is materialized. |
| Property affordance `uav:browseName` | **Default** | The affordance map key is used as the local name and BrowseName `1:<key>`. |
| Property affordance `uav:id` | **Default** | Deterministic NodeId by Annex G.1: `ns=1;s=/nsu=<escaped model NamespaceUri>;<rootLocal>/nsu=<escaped model NamespaceUri>;<propertyLocal>`. |
| Property DataSchema `type` or an unrecognized `type` | **Default** | The canonical table of WoT Binding §6.11.4: `boolean` → `Boolean`, `integer` → the **abstract** `Integer` (`i=27`), `number` → the **abstract** `Number` (`i=26`), `string` → `String`, refined by `contentEncoding: base64` → `ByteString`, `format: date-time` → `DateTime`, `format: uuid` → `Guid`, `format: uri` → `UriString`. An explicit `uav:dataTypeId` or `uav:mapToType` outranks the inference. Anything unrecognized falls back to `BaseDataType` (`i=24`). A bare `integer` or `number` is deliberately abstract: the schema states only that the value is whole or numeric, and a concrete width is recovered from an annotation rather than guessed. |
| Property `readOnly` and `writeOnly` | **Default** | Missing flags mean read/write access (`CurrentRead \| CurrentWrite`, value `3`). If both flags are `true`, the zero-access result is coerced to `CurrentRead` (`1`); this is an arbitrary safety default and should be specified explicitly. |
| Property `title` | **Default** | No `DisplayName` field is materialized for the variable. A `titles` map materializes one `LocalizedText` per locale, the default locale's entry first (Section 9.1.1). |
| Property `description` | **Default** | No `Description` field is materialized for the variable. A `descriptions` map materializes one `LocalizedText` per locale. |
| Property `uav:valueRank` (Sections 7, 9.1) | **Default** / **Fails** | Absent: `ValueRank` `-1` (Scalar), which is what a NodeSet omits. Present: the stated rank, so `-3`, `-2`, `-1`, `0` and a fixed positive rank stay distinct. Not an integer literal, or below `-3`: `InvalidValueRank` error. |
| Property `uav:arrayDimensions` (Sections 7, 9.1) | **Default** / **Fails** | Absent: no `ArrayDimensions` attribute. Present: the ordered bounds, with `0` meaning a dimension whose length is not fixed. Not an array of non-negative integers, a length other than a fixed `uav:valueRank`, or any dimension against a rank that fixes none: `InvalidValueRank` error. |
| Property type definition | **Default** | `HasTypeDefinition` to `BaseDataVariableType` (`i=63`). An affordance that binds itself to `PropertyType` (`i=68`) is held by `HasProperty` rather than `HasComponent`, which is the only ReferenceType OPC 10000-3 reaches a Property through. |
| Action affordance `uav:browseName` | **Default** | The affordance map key is used as the local name and BrowseName `1:<key>`. |
| Action affordance `uav:id` | **Default** | Deterministic NodeId by Annex G.1: `ns=1;s=/nsu=<escaped model NamespaceUri>;<rootLocal>/nsu=<escaped model NamespaceUri>;<actionLocal>`. |
| Action `title` | **Default** | No `DisplayName` field is materialized for the method. |
| Action `input` / `output` (Section 9.1) | **Default** / **Fails** | Absent: no argument Property. Present: an `InputArguments` / `OutputArguments` Property of `Argument[]`. Missing multi-argument order fails with `MethodArgumentOrderAmbiguous`; invalid schemas or ordering fail with `MethodArgumentSchemaInvalid`. See [Method arguments](#method-arguments-section-91) for mapping and order rules. |
| Event affordance `uav:browseName` | **Default** | The affordance map key is used as the local name and BrowseName `1:<key>`. |
| Event affordance `uav:id` | **Default** | Deterministic NodeId by Annex G.1: `ns=1;s=/nsu=<escaped model NamespaceUri>;<rootLocal>/nsu=<escaped model NamespaceUri>;<eventLocal>`. |
| Event `title` | **Default** | No `DisplayName` field is materialized for the event type. |
| Event type abstraction/supertype | **Default** | Event affordances materialize as non-abstract `UAObjectType` nodes with inverse `HasSubtype` to `BaseEventType` (`i=2041`), unless the affordance carries `uav:conditionType` or `uav:conditionTypeId`. A Condition event derives from the named ConditionType instead (WoT Binding Section 13.2). A `uav:conditionType` and a `uav:conditionTypeId` naming different types **fail** (`ConditionTypeConflict`). |
| Event source (OPC 10000-3 §7.15) | **Default** | A Thing Model's projected ObjectType or VariableType carries a forward `GeneratesEvent` reference to each event type. A Thing Description projects an Object or Variable, which cannot be the source of `GeneratesEvent`, so its events are declared by its type instead: an event the bound type already declares (matched by qualified BrowseName against the local context's declarations) needs nothing more, and every other one is declared by a synthesized non-abstract `<rootLocal>Type` (BrowseName `1:<rootLocal>Type`, NodeId by Annex G.1 from that name) that derives from the bound type, or from `BaseObjectType` / `BaseDataVariableType` when the document binds none, and becomes the instance's `HasTypeDefinition`. Going from a NodeSet, an instance's event affordances are the events its type definition and that type's supertypes generate; a forward `GeneratesEvent` on the instance itself is still read. A single readable document folds a type that only carries the instance's events back into the instance - its supertype becomes the type binding - while a document set gives it a Thing Model of its own. |
| Event `data` (Section 13.3) | **Default** / **Fails** | Absent, or a member naming a field the projected type inherits: no Node is materialized, because `BaseEventType` and the ConditionTypes already declare those fields and `ConditionId` is the Condition's NodeId Attribute rather than a Variable. A member the type adds becomes a Property (`HasTypeDefinition` `PropertyType`, NodeId `ns=1;s=/nsu=<escaped model NamespaceUri>;<rootLocal>/nsu=<escaped model NamespaceUri>;<eventLocal>/nsu=<escaped model NamespaceUri>;<fieldLocal>` (Annex G.1)) whose DataType resolves by the property rules above, with `uav:valueRank` defaulting to `-1`, `uav:arrayDimensions` and `description` carried across, and `HasModellingRule` `Mandatory` when the schema lists the member in `required` and `Optional` otherwise. A member that is not a DataSchema, or that reaches a BrowseName another member already reached, **fails** (`EventFieldInvalid`) and is carried verbatim through residue. |
| `uav:conditionAction` / `uav:actsOn` (Section 13.4) | **Default** / **Fails** | Absent: the Method is a component of the Thing with no `MethodDeclarationId`. Present and admitted by the ConditionType the target event projects: the Method takes the base-namespace BrowseName of the named Condition Method, carries the OPC 10000-9 declaration as its `MethodDeclarationId` (`Acknowledge` `i=9111`, `Confirm` `i=9113`, `AddComment` `i=9029`, `Enable` `i=9027`, `Disable` `i=9028`) and becomes a component of the EventType instead of the Thing. A Method the projected ConditionType does not declare — `Acknowledge` or `Confirm` against a plain `ua:ConditionType` — **fails** (`ConditionActionNotDeclared`). |
| Unknown event member `uav:severity` | **Default** | WoT Binding 1.1 defines no such term. A document that carries one is consumed permissively: the member is ordinary unknown residue, nothing is materialized from it, and no `Severity` Property is synthesized. Strict authoring reports it as an unknown term. |
| `uav:modellingRule` on a property or action | **Default** | No `HasModellingRule` reference is materialized. |
| `uav:hasComponent` / `uav:componentOf` entry has no matching typed ReferenceType link | **Default** | `HasComponent` is used for the component reference. |
| Link `rel` names a ReferenceType the local context holds (Sections 5.1.2, 5.1.5 and 6.2) | **Default** / **Fails** | The relation is created with that exact ReferenceType, stated as a NodeSet-local NodeId. A `rel` matching the ReferenceType's **InverseName** clears `IsForward`; a symmetric ReferenceType reads forward under its BrowseName in both directions. A `rel` matching more than one ReferenceType with no `uav:refId` to settle it: `ReferenceTypeAmbiguous` error. A `rel` or `uav:refId` naming a Node of another NodeClass: `ReferenceTypeNodeClassInvalid` error. A `rel` and a `uav:refId` naming different ReferenceTypes, or a `uav:refId` naming none of an ambiguous name's candidates: `ModelConceptConflict` error. Nothing falls back to `HasComponent` or to a standard alias. |
| `uav:inverseName` / `uav:symmetric` on a document that projects a ReferenceType | **Default** | Absent: the ReferenceType is materialized with no `InverseName` and `Symmetric` `false`. Present: they become the projected Node's `InverseName` (tagged with the document's default locale) and `Symmetric` Attributes, which is what lets a local context built from documents alone resolve an inverse relation. |
| Binding link has no resolvable model-name relation and no `uav:refId` | **Default** | The link maps to `Organizes`. A typed link names its ReferenceType directly in `rel` (`ua:HasComponent`, `ua:HasInterface`, `ua:NonHierarchicalReferences`). |
| Reference link points to another Thing by URI and no resolver is supplied or the resolver cannot find `uav:id` | **Default** | The reference is omitted and a warning diagnostic is emitted; no placeholder NodeId is generated. |
| Invalid namespace-qualified `uav:id` / `uav:browseName` syntax or unbound compact-name prefix | **Fails** | An error diagnostic is emitted; `ToNodeSet` throws even though synthesis continues far enough to collect diagnostics. |
| Event affordance says `@type: uav:eventType` and carries `uav:isEvent` | **Default** | WoT Binding 1.1 defines event identity with the `@type` annotation and defines no `uav:isEvent` term. The unknown member is preserved as residue and reported as an unknown term in strict authoring. |
| `uav:isComposite` (Section 6.1) | **Default** / **Fails** | Absent: the type is treated as atomic and no `HasComponent` walk is forced. Malformed (non-boolean): `InvalidModelVocabularyValue` error and `ToNodeSet` throws. Present and valid: the flag has no distinct readable NodeSet structure, so it is carried verbatim through the `uav:nodes` residue and restored on the reverse conversion. |
| `uav:contains` (Section 6.3) | **Default** / **Fails** | Absent: sub-components come from links only. Malformed (not an array, or an entry that does not match a link `uav:refName` declared on the same type): `InvalidContainment` error. Present and valid: preserved via residue. |
| `uav:containedIn` (Section 6.3) | **Default** / **Fails** | Absent: no parent is recorded. Malformed (not a non-empty string, or naming the type itself, which is a cycle): `InvalidContainment` error. The reciprocal "the named composite exists" check is cross-document and out of scope for the single-document converter, which validates range and self-cycle only. Present and valid: preserved via residue. |
| `uav:unitProperty` (Section 6.4) | **Default** / **Fails** | Absent: the affordance names no unit Property. Malformed (not a canonical RFC 6901 pointer of the form `/properties/<name>`, naming the affordance that carries it, or resolving to something other than a sibling property affordance whose DataSchema `type` is `string`): `InvalidUnitPointer` error. Present and valid: the named affordance becomes the annotated Variable's own `EngineeringUnits` Property (`HasProperty`), unless it states its own `uav:componentOf`. |
| `uav:engineeringUnits` (Section 6.4.1) | **Default** / **Fails** | Absent: no `EUInformation` value is materialized. Malformed (not an object carrying `namespaceUri`, an integer `unitId` and `displayName`): `InvalidEngineeringUnits` error. Present and valid: the affordance's Variable gets `DataType` `EUInformation` (`i=887`) — unless `uav:mapToType` pins another — and a `Value` holding the `EUInformation` in its default XML encoding (`i=888`). |
| `minimum` / `maximum` and `uav:euRange` | **Default** / **Fails** | A property with `@type: uav:separateEngineeringRange` has payload-only bounds; `uav:euRange` carries any engineering endpoints. The revision string alone does not change established legacy bounds. Reversed bounds, non-finite engineering endpoints, and disagreement with an established native `EURange` are reported. No native `EURange` Property is created from range metadata alone. |
| `uav:instrumentRange` (Section 6.4.1) | **Default** / **Fails** | Absent: no `InstrumentRange` Property. Malformed, or an engineering range not contained in it: `InvalidRangeValue` error. Present and valid: an `InstrumentRange` Property (`Range` `i=884`, `HasModellingRule` `Optional`) holding the interval. |
| `uav:scaleFactor` (Section 6.4) | **Default** / **Fails** | Absent: identity scaling (factor `1`). Malformed (not a non-zero number): `InvalidModelVocabularyValue` error. Present and valid: preserved via residue. It is a static presentation and transport transform, never derived from — nor used to derive — `EngineeringUnits`, `EURange` or `InstrumentRange`. |
| `uav:decimalPlaces` (Section 6.4) | **Default** / **Fails** | Absent: no rounding is recorded. Malformed (not an integer greater than or equal to zero; `2.0` is rejected as a non-integer literal): `InvalidModelVocabularyValue` error. Present and valid: preserved via residue. |
| `titles` / `descriptions` (Section 9.1.1) | **Default** / **Fails** | Absent: the singular member materializes one `LocalizedText` using its effective language. Present: every plural entry is authoritative. The singular member repeats the default-locale entry when present; otherwise it repeats the code-point-first language entry and uses a node-local override for that source locale. A missing default locale is valid. A missing singular member, an inconsistent fallback, or an incorrectly language-tagged fallback produces `InvalidLocalizedText`. |
| `uav:semanticId` (Section 6.7) | **Default** / **Fails** | Absent: no semantic reference is recorded. Malformed (not an absolute IRI with a scheme): `NonAbsoluteIri` error. Present and valid: preserved via residue. |
| `uav:metadata` (Section 6.7) | **Default** | Absent: nothing is recorded. Present: opaque; carried verbatim through residue, never validated and never a reason to reject the document (Section 6.7). |
| `uav:propertyConfiguration` (Section 6.7) | **Default** | Absent: nothing is recorded. Present: opaque per-affordance configuration; carried verbatim through residue and never validated. |
| `uav:actionConfiguration` (Section 6.7) | **Default** | Absent: nothing is recorded. Present: opaque per-affordance configuration; carried verbatim through residue and never validated. |
| `uav:eventConfiguration` (Section 6.7) | **Default** | Absent: nothing is recorded. Present: opaque per-affordance configuration; carried verbatim through residue and never validated. |
| `uav:includeInherited` (Section 6.8) | **Default** / **Fails** | Absent: no inheritance-span flag is recorded. Malformed (non-boolean): `InvalidModelVocabularyValue` error. Present and valid: preserved via residue. |
| `uav:additionalProperties` (Section 6.8) | **Default** / **Fails** | Absent: no open-content flag is recorded. Malformed (non-boolean): `InvalidModelVocabularyValue` error. Present and valid: preserved via residue. |
| `uav:browsePathAnchor` (Section 5.1.4) | **Default** / **Fails** | Absent: a relative `uav:browsePath` resolves against the nearest enclosing `uav:id`. Malformed (not an ExpandedNodeId): `ValidationError` error; the session-local `ns=<index>` form is reported `NonPortableIdentity` (an error unless `AllowNonPortableIdentifiers` is set). Present and valid: preserved via residue. |

## Portable identity and preservation semantics

Use `WotNodeSetConverter.FromNodeSetTypeModel` to emit a standalone type
Thing Model with its logical `id`. When no authored ID exists, the converter
derives the ID from the resolved native type's namespace and typed identifier.
The namespace must match exactly one direct `Model` entry; `RequiredModel`
entries do not establish ownership. A NodeSet without a matching `Models` entry
cannot generate a standalone type model. This ID identifies the type, not a revision,
and does not authorize publication.

For a standalone type model with no authored `version.model`, the converter
uses the owner's first non-empty `Version`, `ModelVersion`, or
`PublicationDate`, in that order. No revision metadata means the converter
omits `version.model` and reports a warning. A supplied NodeSet2 byte sequence
preserves the original date attribute spelling; an in-memory NodeSet uses the
date's NodeSet2 serialization. Authored IDs and version members are retained.

Use `FromNodeSetTypeModelDocumentsAsync` to apply the same rules to a verified
set. It keeps document order, hrefs and typed links, and rejects the whole set
if a logical ID identifies two distinct native types, even when the version
labels differ. This conversion does not publish the resulting documents.

`WotDeclarationCorrespondence.VerifyDirectAffordance` checks an
`uav:instanceOfDeclaration` assertion on a direct TD property, action, or
event. Supply the admitted TD's location and occurrence pointer, plus the
applicable parent TM's exact location, SHA-256 pin, and received bytes. The
authority must establish the full assignment for that exact TD representation
and occurrence, including whether an empty assignment is valid under the
effective model. The verifier checks same-kind declaration pointers and exact
set equality without doing retrieval or inferring an assignment from names or
types. An omitted assertion is returned as unknown, not as an empty assignment.

`VerifyForwardComponent` uses the same fact for a forward standard component
link to an admitted Object TD. The application supplies the exact child TD
pin and bytes; a correspondence assertion on the link must select a component
template's `uav:declaration`, not the referenced type. The fact retains both
document pins even when the role assertion is omitted. It verifies one
authored edge, not an ancestor path. Custom reference types and declarations
stored in inherited or imported models are outside this verifier's scope.

The following sections describe generated NodeId identity and the distinct
measurements used for preserved JSON values.

### Verified linked document sets

`WotNodeSetConverter.FromNodeSetDocumentsAsync` exports a linked set and
reconstructs it before returning success. Each document root owns a disjoint
partition of the source. Methods, their argument Properties, and nested
Variables stay with their owner. Instance declarations, including nested Objects,
stay in their owning type's partition. Standalone nested Object instances and
EventTypes have separate document roots. References can point at Nodes in other
partitions.

Complete readable partitions omit `uav:nodes`. A partition requiring exceptional
preservation carries its complete authoritative `uav:nodes` representation,
not a delta to overlay on readable siblings. The namespace/model/alias tables,
values, permissions, and extensions remain part of the fidelity check. Duplicate
native ownership, conflicting shared headers, and attempts to add readable Nodes
to another native partition are rejected.

Native records retain explicit empty strings and arrays as distinct from absent
members. Readable structures can resolve authoritative DataType definitions in
native sibling partitions without copying those Nodes into their own partition.
Readable structure definitions include the complete inherited field prefix;
native preservation keeps the source's original field list when it declares
only new fields. Scalar Values remain scalar when the ValueRank also permits
arrays; no array rank is inferred from the current Value alone.
Generated event data is checked against the event's identity and the complete
set of inherited fields before it is excluded from JSON residue. A typed link
with a shared inverse name uses `uav:refId` to select the exact ReferenceType;
the reference direction and target must still agree with the source.

`WotNodeSetConverter.CompareDocumentSet` compares the reconstructed set with
its source, normalizing only the order of top-level Node records that partitioning
can regroup. Reference direction and order, definition-field and argument order,
attributes, values, and metadata remain compared. The synchronous
`FromNodeSetDocuments` API produces the readable candidate; use the asynchronous
API when verified reconstruction is required.

`MergeNodeSetPartitions` applies the same bounded ownership and header rules
to already converted partitions without modifying its inputs. The registry
uses this when preparing one runtime source from several documents that declare
the same model. Shared model ownership joins their activation closure; unrelated
readable documents do not become one atomic closure merely because their NodeIds
use the same namespace.

Generated Double defaults, ranges, and sampling intervals use the shortest
round-trip spelling. Received numeric literals retain their validation rules.

An initial NodeSet Variable value becomes `default`, not `const`: an initial
value does not make the Variable immutable. Authored `const` constraints remain
preserved when converting a WoT document through a NodeSet.

Readable schemas include standard scalar subtypes such as QualifiedName,
LocalizedText and UtcTime. DateTime and UtcTime use `format: "date-time"`,
including method arguments and array elements. Unknown element types omit an
empty `items` schema; `uav:mapToType` and `uav:valueRank` retain the native type
and rank independently.

Locally declared DataTypes follow their unambiguous `HasSubtype` chain to a
known value shape, including inside arrays, matrices, method arguments and
event fields. Structures and unions use `type: "object"`; enumerations and
integer-backed OptionSets use `type: "integer"`. The abstract Number, Integer
and UInteger types retain their numeric shapes without selecting a concrete
width. The definitive `uav:mapToType` remains the declared DataType; its
definition supplies the structure fields or enumeration values.

Scalar-or-array ranks use `oneOf`, not a top-level scalar type. Missing,
cyclic, conflicting or contradictory datatype ancestry does not receive a
guessed type. External model dependencies are not fetched implicitly.

```csharp
WotConversionResult<WotDocumentSet> exported =
    await WotNodeSetConverter.FromNodeSetDocumentsAsync(
        nodeSet, "pump", nodeResolver: resolver, cancellationToken: ct);
if (!exported.Success)
{
    throw new InvalidOperationException(string.Join(Environment.NewLine, exported.Diagnostics));
}
using WotDocumentSet documents = exported.Value!;
foreach (WotDocumentSetEntry entry in documents.Entries)
{
    Console.WriteLine($"{entry.Href}: {entry.Document.Utf8Json.Length} bytes");
}
```

Opaque preservation is not limited to `uav:nodes`. Extension members and WoT
metadata without a native NodeSet mapping are retained as JSON residue while
the converter processes the document's supported readable members. For example,
an unsupported future `uav:nodes` grammar is not parsed: the converter reports
the unsupported profile and retains the complete object as opaque residue
instead of discarding it or guessing how to interpret its records. This does
not bypass validation of supported content; malformed supported grammars and
invalid archival digests remain errors.

When an archival `uav:nodeSet` is present, known readable facts are checked
against that baseline and conflicts are reported rather than overwritten.
Routing-only enrichment does not grant permission to add or replace archived
model facts. If the structured projection cannot reproduce the source, the
converter emits the envelope without `uav:nodes`. Older fallback documents may
contain an incomplete `uav:nodes`; the converter accepts it with a warning only
when it matches the complete projection regenerated from the validated envelope.
A truncated legacy projection remains a conflict because it cannot be
distinguished from a projection with deleted records. The configured
`MaxXmlDepth` also applies when exporting or restoring an envelope.

### Generated document-set limits

Converter callers can set `MaxDocumentSetDocuments`, `MaxDocumentSetDepth` and
`MaxDocumentSetBytes` independently of external resolver limits. Generated
document count, containment depth and cumulative JSON bytes are checked during
conversion, including preservation partitions. Defaults impose no additional
set-wide ceiling, preserving existing large companion-model conversions.
Hosts processing untrusted input should set all three limits.

### Generated NodeIds follow Annex G.1

A document that authors no `uav:id` gets a **generated** NodeId, and the
generation is the Annex G.1 formula rather than a convenience of this
implementation:

> `GeneratedNodeId(U, P) = "nsu=" + U + ";s=" + P`

`U` is the NamespaceUri the synthesized Node is created in, and `P` is the
Node's absolute browse path in OPC 10000-4 Annex A.2 relative-path syntax: each
element is preceded by `/`, an element of the base OPC UA namespace is written
bare, any other element is `nsu=<percent-encoded NamespaceUri>;<name>`, and the
Annex A.2 reserved characters `&/.<>:#!` are escaped with `&` inside a name. A
NodeSet file carries the same identity in its NodeSet-local spelling,
`ns=1;s=<P>`, because namespace index 1 is `U`; the reverse mapping renders it
back as `nsu=U;s=P`.

`WotPortableIdentity.GenerateNodeId` / `GenerateBrowsePath` is the single
implementation, so a conversion and a published Annex G.1 vector measure the
same function. The same class answers `IsPortableNodeId`,
`IsPortableQualifiedName` and `IsResolvableBrowsePath`, which the
conversion's Section 5.1.1 and 5.1.4 validation calls.

The leading separator, per-element namespace qualification and escaping make
the generated identity injective. A member named `A/B` of `Root` has a different
identifier from a member named `B` of `Root/A`, and a base-namespace
`InputArguments` has a different identity from a model member with the same
name. A document-authored `uav:id` always wins over generation; author one when
the identity must be fixed independently of its browse path.

<a id="preservation-digests-and-the-two-things-that-can-be-measured"></a>

### Preservation digests, equality and size

Annex G distinguishes retained-byte digests, JSON-value equality and
compact-received-form size. This implementation keeps those operations separate.

* **Retained-byte digests.** Residue digests hash the decoded bytes without
  canonicalization or reformatting. The `sha256` of a `uav:nodeSet` envelope
  and `wot:sourceDigest` of a projection source also hash retained bytes.
  A mismatch is an integrity error.
* **JSON-value equality.** `WotDocument.ToCanonicalUtf8` writes the RFC 8785
  (JCS) form used by the Section 9.4 residue-conflict comparison. Object
  member order, equivalent escapes, and `1.0` versus `1` do not create
  conflicts. Numbers that cannot be represented without precision loss,
  such as `9007199254740993`, produce diagnostics; comparison then uses the
  written forms. Preservation digests do not hash this canonical form.
* **Compact-received size.** Section 6.6's opaque-object limit measures the
  received JSON after removing only RFC 8259 whitespace outside strings.
  Member order, number spelling and string escapes remain unchanged.
  For example, `1.0` still counts as three UTF-8 bytes, not one. Depth and
  key-count limits apply to the parsed value.

### Unmapped reference vocabulary is residue

The Binding vocabulary does not define `uav:capability`,
`uav:componentModel`, `uav:reference`, `uav:congruentType`,
`uav:congruentTypeName` or `uav:nameNamespace`. The converter treats them as
unmapped JSON and carries them through the Section 9 `uav:nodes` residue
mechanism without creating References or emitting a permissive-mode diagnostic.

Use the following Binding forms to state those relationships:

| Unmapped term | Binding form |
| --- | --- |
| `uav:componentModel` | link `rel` names `ua:HasComponent` directly |
| `uav:capability` | link `rel` names `ua:HasInterface` directly |
| `uav:reference` | link `rel` names `ua:NonHierarchicalReferences` directly |
| `uav:congruentType` + `uav:congruentTypeName` | Section 5.2.1 type binding with `@type` and a `ua:HasTypeDefinition` link |

See [Resolving a type binding: the local context](WotBindings.md#resolving-a-type-binding-the-local-context)
for the Section 5.2.1 binding rules.

### Condition events derive from their ConditionType

A projected event normally derives from `BaseEventType` (`i=2041`). If the event
affordance carries `uav:conditionType` or `uav:conditionTypeId`, Section 13.2
instead makes the event type derive from the named ConditionType. The Condition
mapping is summarized in [Alarms and Conditions](WotBindings.md#alarms-and-conditions).

This changes event-filter behaviour. A client filtering for `BaseEventType`
subtypes still matches the projected Condition event, but a client that assumed
the exact immediate supertype was `BaseEventType`, or that selects
Condition-specific fields, observes a different type hierarchy and field set.

### Event fields come from the type, not only from the document

The fields a notification carries are declared by `BaseEventType` and, for a
Condition, by the ConditionTypes of OPC 10000-9 — types a converted NodeSet
almost never contains. Both directions therefore read one table of those
declarations rather than the Nodes:

- going **from** a NodeSet, an event affordance's `data` object states the
  effective field list of the projected type — the inherited fields in
  inheritance order, then the Variables the type declares itself in the order
  its References state them — so a document describes the notification a
  consumer actually receives rather than an empty schema;
- going **to** a NodeSet, only the members the projected type *adds* become
  Nodes, because re-declaring an inherited field would leave a Server holding
  two declarations of one field.

A NodeSet holding an Object and the EventType it raises is projected about the
**Object**: an EventType something else generates is a declaration that Node
uses, not the subject of the document.

The `data` object states what a notification *carries*; the affordance's `tm:ref`
and `uav:eventSelectClauses` state what a MonitoredItem *asks for* (Section 6.1).
The schema is derived from the type; the request is a link to the EventType
definition the fields come from, refined by the clauses the affordance writes,
and where the affordance states neither a consumer selects the eight mandatory
`BaseEventType` fields.

Going **from** a NodeSet, an EventType Node becomes a Thing Model of its own
whose root carries `uav:eventType`, the portable `uav:id`, and the effective
`data` schema with a `uav:fieldOrder` on every walked object of more than one
property — which is exactly the EventType definition a fast path derives its
baseline from. Where a document set carries that sibling document, the Object
or ObjectType that raises the event names it with `tm:ref`; a document that
projects the EventType itself keeps its inline definition and does not reference
itself.

Going **to** a NodeSet, the link is resolved before the EventType's fields and
Condition Methods are synthesized, so an affordance that declares no `data` of
its own materializes the field set the linked definition declares. The clause
list itself projects to no Node — it is a client-side request rather than a
model fact — and the OPC UA binding runtime compiles the resolved selection into
the `EventFilter.SelectClauses` of the MonitoredItem (see
[WotBindings.md](WotBindings.md#event-field-selection-tmref-and-uaveventselectclauses)).

### Resolving a stated selection needs the asynchronous conversion

An EventType definition is a *document*, so deriving a selection means following
a document link. Only `WotNodeSetConverter.ToNodeSetResultAsync` does that, and
only when it is given an `IWotThingResolver` holding the local document context
of Section 5.1.5:

```csharp
WotConversionResult<UANodeSet> result = await WotNodeSetConverter
    .ToNodeSetResultAsync(document, options, thingResolver, cancellationToken: ct)
    .ConfigureAwait(false);
```

The synchronous `ToNodeSetResult` and `ToNodeSet` follow no link. An affordance
that states a selection — a `tm:ref`, `uav:eventSelectClauses`, or both — is
therefore reported with `WotDiagnosticCode.EventSelectionUnresolved` rather than
converted, because an EventType materialized without the fields its linked
definition declares is indistinguishable from one that never had any. Where
every reference a document writes is local to that document,
`NullWotResolver.Instance` is the explicit "no external resolution" policy that
still takes the asynchronous path. An affordance that states no selection needs
no resolution: it takes the implicit `BaseEventType` default and converts
synchronously as before.

## DataType definitions (Section 6.11)

WoT Binding §6.11 gives Structures, Unions, Enumerations, OptionSets and
SimpleDataTypes a readable vocabulary, so that defining one is no longer on
its own a reason to fall back to the native `uav:nodes` projection. §6.11.8
states that as a completeness contract: a fact the clause covers **shall** be
emitted readably and **shall not** be the reason a converter adds `uav:nodes`.

Both directions are implemented.

**Authoring.** `uav:dataTypeDefinitions` on the Thing root holds the
definitions. Each is a JSON-LD node with an `@id`, a `@type` of
`uav:StructureDefinition`, `uav:EnumDefinition` or `uav:SimpleDataType`, and a
`uav:dataTypeName`. The complete definition occurs in exactly one place and
every other occurrence is an `@id`-only reference; two occurrences that each
contribute properties are rejected rather than merged, because merging two
ordered field lists has no defined answer.

**Identity.** `uav:dataTypeId` states the NodeId where the author wants to.
Otherwise it is derived from `uav:dataTypeName` alone as
`nsu=<NamespaceUri>;s=DataTypes/<Name>`, so the same definition read from a
differently ordered or differently nested document still lands on the same
Node. A field may name a sibling definition by its JSON-LD `@id`; that `@id`
is a graph identifier and is resolved to the sibling's NodeId, never read as
a NodeId itself.

**Inference.** A DataSchema with no explicit definition infers one, but only
where it determines every required fact — inference fails rather than guesses:

| Schema | Result |
|---|---|
| `type: object` with one property | A Structure. |
| `type: object` with more than one property | Requires `uav:fieldOrder`; JSON member order carries no meaning, so without it the encoding order is unknowable and inference **fails**. |
| `required` | Decides `IsOptional`; all required gives `Structure`, otherwise `StructureWithOptionalFields`. |
| `uav:structureType: Union` | A Union. |
| `type: integer` with `oneOf` branches carrying `const` and `uav:enumName` | An Enumeration. |
| `type: integer` with a bare `enum` array | **Not** an Enumeration: it states values but never names them. |
| A bare `integer` or `number` **inside a Structure field** | **Fails.** It is honest about a scalar Variable, where the abstract type permits subtype values, but inside a Structure accepting them would need a subtyped-value kind the schema has not asked for. |
| A custom type named without `uav:dataTypeSubtypeOf` | **Fails.** §6.11.4 forbids a custom type subtyping the abstract `Integer` or `Number`. |

**Encodings.** A non-abstract Structure or Union exposes `Default Binary`,
`Default XML` and `Default JSON`, with identities derived by appending
`/Default Binary` and so on to the type's own identity. An abstract type is
refused encoding identities outright. A concrete type used only inside other
Structures — never directly in an ExtensionObject — may set
`uav:hasDefaultEncoding: false`, and then no encodings are generated for it;
the term is refused on any kind that has no encodings to begin with.

An `OptionSet` states a base of `Byte`, `UInt16`, `UInt32` or `UInt64` wide
enough for its highest authored bit. The abstract `UInteger` is not legal: the
base has to say how many bits exist, and an abstract type says only that there
are some.

**NodeSet to WoT.** Every DataType a NodeSet defines is emitted back into
`uav:dataTypeDefinitions`. Whether a definition is an enumeration is decided
by the shape a NodeSet actually gives it — an enumeration field carries a
value and no DataType, a structure field the reverse — because the file states
no kind directly. The same is true of the structure kind: only `IsUnion` is
recorded, so optionality and subtype allowance are read back off the fields.
An encoding link is searched from both ends, because a NodeSet may write it
from either and real companion models write it from the Object. An alias is
resolved rather than emitted, since a name like `DataType="Structure"` means
nothing outside the document that defines it.

**Known gap.** An inferred definition's own DataSchema terms
(`uav:fieldOrder`, `properties`, `required`, `oneOf`) still travel as residue
rather than being re-derived from the definition, so a document that relies on
inference does not yet reproduce byte-identically and keeps its `uav:nodes`
projection. Closing it is the canonical-schema equivalence of §6.11.6:
derive the schema from the definition, normalize both, and require the two
semantic normal forms to be equal.

## Model and platform vocabulary (Section 6)

The WoT Binding Section 6 model- and platform-vocabulary terms
(composition, containment, naming, semantics, inheritance) and the
anchored browse-path term of Section 5.1.4 are **readable annotations**:
they record OPC UA model facts but have no distinct structure that this
converter materializes into the readable NodeSet (it does not model, for
example, a `HasDictionaryEntry` structure). The converter therefore
handles them in one direction with full round-trip fidelity:

- **WoT to NodeSet.** Each term is validated during synthesis against
  the per-term domain and range table of Section 7. A malformed value is
  an error (Section 7 requires a consumer to treat the document as
  invalid rather than repair it), so `ToNodeSet` throws and
  `ToNodeSetResult` reports the diagnostic. A well-formed value is
  carried unchanged through the generic `uav:nodes` residue mechanism.
- **NodeSet to WoT (reverse).** These readable terms are not synthesized
  from a plain NodeSet. When a NodeSet carries a structure that the
  readable vocabulary cannot yet express, the complete `uav:nodes`
  native projection preserves it losslessly, and any residue previously
  captured for a term is re-applied by JSON Pointer.
- **Round-trip.** A document carrying these terms survives
  WoT → NodeSet → WoT unchanged. Affordance-level terms
  (`uav:scaleFactor`, `uav:decimalPlaces`, `uav:semanticId`) are
  preserved under the affordance's projected local name, so an affordance
  that also carries `uav:browseName` round-trips under that browse name's
  local part rather than its original map key.

<a id="opaque-object-bounds"></a>

The opaque terms `uav:metadata`, `uav:propertyConfiguration`,
`uav:actionConfiguration` and `uav:eventConfiguration` are never read and
never cause rejection; they are carried verbatim. Their **shape** is
checked, because a consumer that must carry a value unchanged and must
not reject it is otherwise obliged to carry an unbounded, unattributable
value (Section 6.6): every top-level key is an absolute IRI or a compact
IRI whose prefix the document's `@context` binds, and the object stays
within 65 536 octets in the **compact received form** of Annex G.4 (see
[Preservation digests, equality and size](#preservation-digests-equality-and-size)),
32 levels of nesting and 256 top-level keys. Revision 1.0 stated no key
rule, so a document whose keys are not namespaced is **preserved** and
reported as deprecated rather than rejected; strict conformance (below)
turns the same finding into an error.

## Conformance claims and strict mode (Sections 4.1, 6.1, 6.6 and 11)

The following terms carry document-level metadata or annotate event
affordances and security schemes. They do not become Nodes themselves and
survive a round trip verbatim through the residue mechanism:

| Term | Where | What is checked |
|---|---|---|
| `uav:bindingVersion` | TD/TM root | a `<major>.<minor>` revision string (Section 4.1) |
| `uav:profile` | TD/TM root | a non-empty array of `WoT-<name>` conformance claims |
| `uav:eventSelectClauses` | event affordance | a non-empty ordered list of clauses carrying exactly `tm:ref` and a relative `uav:browsePath`, with no two clauses of the final selection materializing the same `data` member path (Section 6.1) |
| `tm:ref` | event affordance and select clause | a document URI with an optional RFC 6901 JSON Pointer resolving, in the local document set, to an EventType definition that carries `uav:eventType`, a portable `uav:id`, an object `data` schema and no selection of its own (Section 6.1) |
| `uav:minimumSecurity` | `auto` security scheme | `uav:securityMode`, `uav:securityPolicy`, or both, and no other member (Section 5.7.1) |

### Authoring a claim and processing one are different acts

Section 4.1 states the two checks side by side and makes them deliberately
different, and `WotNodeSetConverterOptions.AuthoringValidation` selects
between them:

| | Consumer (the default) | `AuthoringValidation = true` |
|---|---|---|
| `uav:bindingVersion` | **shall** be `<major>.<minor>`; a well-formed value this library does not implement is a `UnsupportedBindingRevision` **warning** and is preserved | **shall** name a revision this Binding publishes (`1.0` or `1.1`); anything else is an **error** |
| `uav:profile` | **shall** be a non-empty array of `WoT-<name>` strings; an entry Section 11 does not define is an `UnrecognizedConformanceClaim` **warning** and is preserved | **shall** name only units and profiles Section 11 defines |
| `unit` carrying a quantity kind | a `QuantityKindInUnit` **warning**; the authored value is preserved and never reinterpreted | an **error** (Section 6.4) |

A consumer that rejected a document for naming a revision or a unit it
does not know would be refusing to read a document that is syntactically
valid, whose known terms it understands, and whose unknown terms it is
already required to carry — which is the failure that makes a vocabulary
unextendable. A consumer enforces the syntactic rule in every mode, so a
malformed claim remains an error.

Both published revisions are read here. `WotBindingConformance.SupportedRevisions`
names `1.0` and `1.1`, and the two places revision 1.0 differs — unnamespaced
opaque keys (Section 6.6) and a quantity kind in `unit` (Section 6.4) — are
reported as deprecated and preserved rather than rejected.
`Opc.Ua.Wot.WotUnitMigration.MoveQuantityKinds` is the opt-in helper that moves
such a value to `qudt:hasQuantityKind`; it never invents an engineering unit in
the vacated member, because none is recoverable from a quantity kind, and it
leaves a value alone where the affordance already states a *different* quantity
kind.

`WotNodeSetConverterOptions.ConformanceMode` chooses how strictly the rest
is held:

- **`Permissive`** (the default) processes what it understands and
  preserves the rest. An unknown `uav:` term is carried unchanged as
  residue rather than reported, and an unnamespaced opaque key is a
  warning. This is what Sections 4.1, 6.6, 9.4 and 10.2 require of a
  consumer.
- **`Strict`** additionally reports a `uav:` term this revision does not
  define, an opaque object that breaks the key or bound rules, and —
  where `RequiredConformance` names units or profiles — a claim the
  document does not make. Claiming a profile claims every unit it names,
  so `WoT-Modeller` satisfies a requirement of `WoT-EventMapping`.

Strict mode is for authoring and conformance testing: a misspelled term
should fail there rather than travel silently. It is never the default,
because a consumer is not allowed to reject a document for carrying a
term it does not know.

The revision this library implements, the Section 11 name set, the
opaque bounds and the security strength orders are stated once, in
`Opc.Ua.Wot.WotBindingConformance`; the select-clause term, its shape rules,
its member-naming rule and its documented `BaseEventType` default are stated
once, in `Opc.Ua.Wot.WotEventSelectClauses`. `WotBindingConformance.VocabularyTerms`
contains the revision 1.1 IRIs and the additional Call, projection, declaration,
encoding and event-identity terms implemented by this library. `IsKnownTerm`
recognizes prefixed document terms; `ScopedTerms` / `IsScopedTerm` recognize
the vocabulary IRIs introduced by scoped contexts, such as `uav:unitNamespaceUri`,
`uav:unitId`, `uav:rangeLow` and `uav:sha256`. Pass the compact `uav:` IRI to
`IsScopedTerm`, not the JSON object's short member name. Use these APIs rather
than a fixed term count.

### The `uav:nodes` record grammar is not vocabulary

The member names inside `uav:nodes` — `nodeClass`, `nodeId`, `browseName`,
`references` and the rest — are the lower-camel-case spellings of the UANodeSet
XSD field names. They expand in the record-grammar namespace
`WotBindingConformance.NodesVocabularyNamespace`
(`http://opcfoundation.org/UA/WoT-Binding/nodes/`) rather than in the term
namespace, because they are a versioned record format and not vocabulary that
outlives it. Keeping them apart is also what stops a grammar token from
colliding with a class annotation of the same spelling: a node record's
`dataType` member holds the ExpandedNodeId of a Variable's DataType and is not
the NodeClass annotation `uav:dataType`, and a reference record's
`referenceType` member is not `uav:referenceType`. Strict conformance skips both
structured projections whole, so a record member name is never reported as an
unknown term.

### Generated documents state the revision they were generated against

Section 4.1 requires a *generator* to state `uav:bindingVersion`, because a
generator — unlike a hand author — always knows which revision it emitted. Every
document `FromNodeSet` produces therefore carries
`uav:bindingVersion: "1.1"`. An authored claim wins over that stamp: a document
that declared `1.9` round-trips as `1.9`, because a claim a consumer shall
preserve is not one it may overwrite. A claim that agrees with the stamp is
re-derived rather than also carried as residue.

### NodeClass and ReferenceType vocabulary

The NodeClass annotations and ReferenceType Attributes are:

| Term | Where | What it says |
|---|---|---|
| `uav:referenceType` | `@type` at TM root | the document projects a ReferenceType Node (Sections 5.2 and 6.2.1) |
| `uav:dataType` | `@type` at TM root | the document projects a DataType Node, whose definition travels in `uav:dataTypeDefinitions` |
| `uav:inverseName` | TM root with `uav:referenceType` | the OPC 10000-3 `InverseName`, in the document's default locale |
| `uav:symmetric` | TM root with `uav:referenceType` | the OPC 10000-3 `Symmetric` flag, `false` where absent |

A `@type` carries **at most one** NodeClass annotation — a Node has exactly one
NodeClass — and a second is a `NodeClassAnnotationConflict` error. A document
that sets `uav:symmetric: true` **shall not** carry `uav:inverseName`, because a
symmetric Reference reads the same in both directions; that, and either term on
a document that projects no ReferenceType, is a
`ReferenceTypeProjectionInvalid` error.

WoT Binding 1.1 defines neither `uav:severity` nor `uav:isEvent`. Event identity
comes from the `@type: uav:eventType` annotation alone, and `Severity` is a field
of an occurrence carried by the notification data schema rather than affordance
metadata. Generated documents emit neither member, nothing is synthesized from
either, and permissive conversion preserves either unknown member as ordinary
residue. Strict authoring reports either as an unknown term.

For asynchronous document-set export, supply the locally available dependency
models through `nodeResolver`. `WotDocumentNodeResolver.FromNodeSets` builds this
context directly from source NodeSets, preserving each model's namespace table.
The exporter follows the bounded supertype chain through that context to
recognize EventTypes whose ancestors are defined in another model. Dependency
nodes are used for resolution, not added to the exported source partitions.
Missing or cyclic ancestry is not inferred from a type's name.

## Engineering units, ranges and scaling (Sections 6.4 and 6.4.1)

The default `WotQudtUnitMappingProvider` maps an explicit allowlist of UN/CEFACT
Recommendation 20 codes to `qudt:hasUnit` IRIs and conventional
`qudt:hasQuantityKind` IRIs. The unit identities follow published QUDT
UN/CEFACT common-code annotations. Quantity kinds are explicitly selected defaults, not deductions
from display text; percent has no default quantity kind. Unknown codes and
other unit authorities receive neither annotation. Existing authored quantity
kinds remain authoritative and survive round trips.

Both generated QUDT annotations use an `{"@id": "<IRI>"}` object so they
remain JSON-LD links, including in documents with a default `@language`.

Set `WotNodeSetConverterOptions.UnitMappingProvider` to an
`IWotUnitMappingProvider` for process-specific semantics or additional unit
authorities. Registry hosting and the export command register the default
provider in DI; direct converter calls use the same default without a container.

When the unit provider supplies no quantity kind, the injectable
`IWotQuantityKindMappingProvider` can resolve one from a declaration's portable
NodeId and its engineering-unit authority and identifier. The default
`WotCompanionQuantityKindMappingProvider` contains a bounded allowlist of verified
Pumps, Machinery/Energy, PNEM, ECM and PlasticsRubber/TCD declarations. Namespace
indexes and display text never select a mapping. An inherited declaration with
the same identity uses the same mapping; a different declaration or instance
does not acquire it merely by sharing a BrowseName or VariableType.

The additional unit mappings are:

| UN/CEFACT code | QUDT unit local name |
|---|---|
| `2N` | `DeciB` |
| `C16` | `MilliM-PER-SEC` |
| `C65` | `PA-SEC` |
| `C94` | `PER-MIN` |
| `C97` | `PER-SEC` |
| `D44` | `V-A_Reactive` |
| `F27` | `GM-PER-HR` |
| `G01` | `PA-M3-PER-SEC` |
| `KGS` | `KiloGM-PER-SEC` |
| `S4` | `M2-PER-SEC` |

These units have no global default quantity kind. Verified declarations can
receive linear velocity, frequency, dynamic or kinematic viscosity, sound power
or pressure level, mass flow rate, or reactive power annotations. Sound energy
level, pump specific speed and vacuum throughput remain unit-only rather than
receiving a kind from their dimensions. Reciprocal-time units are not rewritten
as revolutions or radians per time.

Each contextual mapping cites its evidence in the `QuantityKindEnriched`
informational diagnostic. The allowlist is grounded in
[official NodeSets at revision `928a9f4`](https://github.com/OPCFoundation/UA-Nodeset/tree/928a9f4b7378dd2f6cd1a3c88690d5c03857a7b4)
and the unit identities in [QUDT](https://qudt.org/vocab/unit/).
The Pumps declarations `i=12649` and `i=12663` have inconsistent viscosity
metadata. They retain their source units, receive no inferred quantity kind,
and report `EngineeringUnitSemanticConflict` warnings with source provenance.
No new JSON-LD terms are introduced for these diagnostics.

Set `WotNodeSetConverterOptions.QuantityKindMappingProvider` to replace the
companion allowlist. Registry hosting and the exporter register the default
provider in DI; direct converter calls have the same fallback. A quantity kind
returned by `UnitMappingProvider` takes precedence over contextual enrichment;
an authored QUDT annotation takes precedence over either provider.

The converter maps units, engineering endpoints and instrument limits to
distinct OPC UA facts. On a property affordance, the expanded type
`http://opcfoundation.org/UA/WoT-Binding/separateEngineeringRange` makes
`minimum` and `maximum` payload-only constraints. Aliases resolve in that
property's JSON-LD context. Siblings and unmarked legacy bounds retain their
meaning regardless of the Binding revision string.

The [export tool](WotExportTool.md#payload-schemas-and-engineering-metadata)
uses named value schemas with separate `uav:euRange` engineering metadata and
ordinary integer storage bounds. The converter keeps those payload bounds
separate from native engineering limits during import and residue restoration.
It checks supplied engineering endpoints against the preserved native range.
The exporter also writes `uav:withUnit` and code-vocabulary annotations.
These publisher annotations survive round trips as residue.

Five of the `uav:` terms — `uav:engineeringUnits`, `uav:unitProperty`,
`uav:instrumentRange`, `uav:scaleFactor` and `uav:decimalPlaces` — describe the
Variable a **property affordance** projects, and are rejected anywhere else. The
role is decided once, at the document root: the members of the root `properties`
map are property affordances, and everything below one — a member of an action's
`input`, of an event's `data`, or of a property affordance's own DataSchema —
rejects all five. A field of a payload is not a Variable, so it carries no
`EngineeringUnits` Property for a unit to describe, and a `properties` map deeper
in a document is a DataSchema member map rather than an affordance map however it
is spelled.

**NodeSet to WoT.** For every Variable that holds them, the converter decodes
the three OPC 10000-8 Properties:

- `EngineeringUnits` projects to a property affordance of its own. That
  affordance carries `type: "string"` — what a client reads there at run time —
  the definitive `uav:mapToType` `i=887`, and `uav:engineeringUnits` with the
  `EUInformation`'s `namespaceUri`, integer `unitId`, `displayName` and
  `description`. A display string alone cannot recover the authority or its
  machine-readable code.
- The annotated Variable's affordance states `unit` (the `EUInformation`
  `DisplayName`, never a quantity kind) and `uav:unitProperty`, a canonical
  `/properties/<name>` pointer at that sibling affordance.
- `EURange` becomes `minimum` and `maximum`; `InstrumentRange` becomes
  `uav:instrumentRange`.

Only a Property whose value actually decodes contributes. A foreign encoding, a
partial structure or a missing value leaves the Property an ordinary affordance,
the readable mapping is then incomplete, and the `uav:nodes` projection carries
it — a reported gap rather than a number nobody wrote. Nothing is ever derived
from the width of a DataType: an `Int16` reads from −32768 to 32767, and that is
a fact about the machine representation rather than an engineering range.

**WoT to NodeSet.** `uav:engineeringUnits` materializes the `EUInformation`
value; `uav:unitProperty` makes the affordance it names a `HasProperty` child of
the annotated Variable, unless that affordance states its own `uav:componentOf`;
`uav:instrumentRange` materializes the `InstrumentRange` Property. Valid legacy
engineering bounds or explicit `uav:euRange` fill an established, declared
`EURange` only. Ordered payload bounds that cannot round-trip through `Double`,
such as the full `UInt64` interval, remain payload constraints and do not
establish an engineering range. In `uav:euRange`, an omitted endpoint is unknown, an empty
object has two unknown endpoints, and a missing annotation advertises no
separate range. Without native ownership evidence the converter retains this
JSON as residue instead of creating a Property. A preserved native value
remains authoritative and contradictory supplied endpoints are reported.

`uav:scaleFactor` and `uav:decimalPlaces` stay readable annotations carried
through residue. Section 6.4 describes them as a static presentation and
transport transform, so a converter neither derives them from the analog
Properties nor derives those Properties from them; a source NodeSet that states
neither never gains either.

## Localized text (Section 9.1.1)

`DisplayName` and `Description` are `LocalizedText`, and both directions carry
every locale.

**NodeSet to WoT.** The document's default locale is the locale the root Node's
own `DisplayName` (or `Description`) states, declared as the `@language` of the
generated `@context`; a source that names none declares none, and Section
9.1.1's `en` then applies. A Node with one locale writes `title` and
`description` alone. A Node with several writes the plural `titles` and
`descriptions` maps as well. The plural member is **authoritative**: it carries
every locale the source had, and the singular member is the default projection a
consumer that knows nothing of the plural members reads. Where the plural member
has an entry for the document's default locale the singular member is that
entry, so the two never disagree. Where it has **no** such entry — a Node
authored in the plant's language and read against another default locale — the
plural member is still written in full and the singular member carries the entry
whose BCP 47 tag is first in ascending Unicode code-point order (Annex G.3), as
a display fallback that retains its source locale. The document does not claim that text
is written in the default locale, and nothing is pushed into the exceptional
`uav:nodes` projection to say something the plural member already says.

The W3C Thing Description context explicitly gives `title` and `description`
the language `en`. A document-level `@language` does not replace these term
definitions. The converter overrides each term when needed to preserve its
selected language. Untagged source text uses `"@language": null`. A tagged
fallback uses a node-local override for its selected source locale.
Each override retains the term's IRI.

Actions and events inherit the root's term definitions. The converter omits
their local overrides when the inherited language is already correct, except
where the binding requires a local fallback override. Properties and nested
input/output schemas still need overrides after W3C scoped contexts reset the
term definitions. Generated overrides are derived from the source texts and
are not also stored as residue. Authored context extensions remain preserved.

The same problem has a different answer inside `uav:engineeringUnits`. Section
6.4.1 mints `displayName` and `description` there as **short members under a
type-scoped context**, so a root-level override cannot reach them: the scoped
context is entered on that object and nowhere else. Where the EUInformation's
text is not in the document's default locale, the object therefore carries its
own node-local `@context` re-declaring `displayName` as `uav:unitDisplayName`
and `description` as `uav:unitDescription`, each with its selected source locale.
Only untagged source text uses `"@language": null`.
`namespaceUri` and `unitId` are short members of that same scoped context, which
is why the generated document names the Binding context itself
(`http://opcfoundation.org/UA/WoT-Binding/v1.1/opc-ua-wot-binding.context.jsonld`)
alongside the W3C one: a short member is a term only while the context defining
it is in scope, and a document that named only the `uav` prefix would expand
those members to nothing. The identity is version-pinned because a document
states which revision it was written against, and a context that moves under a
document is a document whose meaning changed without it being edited.

**WoT to NodeSet.** A plural member becomes one `LocalizedText` per entry. The
entry written first — the one the Node's own attribute carries — is the
default-locale entry where the map has one and the code-point-first entry
otherwise, which is the same entry the singular member carries, so the round
trip is stable. A singular member alone becomes one `LocalizedText` with its
effective term language. The W3C definitions supply `en` unless an override
changes the term language. An effective `"@language": null` term override
preserves untagged source text.

The same selection is used wherever a term reduces a `LocalizedText` to one
string: a ReferenceType's `uav:inverseName`, and the `displayName` and
`description` of `uav:engineeringUnits`. The `unit` member of the annotated
Variable is taken in that same locale, so a multi-locale `EUInformation` states
one text in both places instead of falling back to preservation because the two
disagree.

The mapping applies to the root, to property, action and event affordances, to
event fields, to `Method` argument descriptions, and to DataType definitions and
their structure and enumeration fields. A field's `DisplayName` maps to `title`.

## ValueRank and ArrayDimensions (Sections 7 and 9.1)

A DataSchema's `type` says whether a value is an array, not which of the five
things an OPC 10000-3 ValueRank says. `uav:valueRank` and `uav:arrayDimensions`
are therefore emitted and read on ordinary Variable affordances as well as on
`Method` arguments, event fields and DataType-definition fields.

The scalar rank `-1` is the default a NodeSet omits, so it is not restated;
`-3` (ScalarOrOneDimension), `-2` (Any), `0` (OneOrMoreDimensions) and every
fixed positive rank are written and read back exactly, and none of them is
collapsed to a scalar. `uav:arrayDimensions` carries one bound per dimension —
`0` for a dimension whose length is not fixed — so its length is the rank by
construction: a count that disagrees with a fixed rank, or any dimension against
a rank that fixes none, is an `InvalidValueRank` error rather than a silently
malformed Variable.

## Method arguments (Section 9.1)

A UA Method's `InputArguments` and `OutputArguments` are the WoT action's
`input` and `output` DataSchemas, in both directions.

**NodeSet to WoT.** The `Argument` structures the argument Properties hold are
decoded into an object DataSchema whose members are the arguments, whose
`uav:fieldOrder` states their declaration order — the order an OPC 10000-4
`Call` is positional over — and whose `required` lists all of them, because a
Call supplies all of them. Each member carries the WoT type members that stand for its DataType, the
definitive `uav:mapToType`, `uav:valueRank`, any `uav:arrayDimensions` and its
`Description`. An argument Property represented by the schemas is not also
emitted as a sibling property of the Thing. A Property whose value cannot be
decoded remains a sibling so no Node is lost. The readable schemas state what
the arguments are and not which Nodes hold them, so the exact NodeId and
attributes of the argument Properties travel in the `uav:nodes` preservation
projection.

For argument properties in another NodeSet, use `FromNodeSetDocumentsAsync`
with a `WotDocumentNodeResolver.FromNodeSets` context that contains the required
models. The converter follows forward `HasProperty` references by namespace URI.
It preserves argument order and resolves each argument's datatype in the
namespace table of the NodeSet that holds the property. Dependency nodes stay
in their own source partitions. An unresolved external method property or an
undecodable external argument value produces `MethodArgumentSchemaInvalid`;
it does not imply a zero-argument method. The same context is required to
validate these readable signatures when restoring preserved native partitions.

**WoT to NodeSet.** Each supplied schema creates an `InputArguments` or
`OutputArguments` Property (`Argument[]`, DataType `i=296`, ValueRank `1`)
held by `HasProperty`. Its generated NodeId appends the bare base-namespace
`InputArguments` or `OutputArguments` name to the action's Annex G.1 path.

A schema naming one DataType through `uav:mapToType`, `uav:dataTypeId`,
`uav:dataTypeName` or inline `uav:dataTypeDefinition` creates one argument.
Its name comes from `uav:browseName`, then `title`, then `Input` or `Output`.
Otherwise, the object schema's members are the arguments. Their DataTypes use
the property mapping rules; `uav:valueRank` defaults to `-1`, and
`uav:arrayDimensions` and `description` are copied to each `Argument`.

`uav:fieldOrder` sets argument order. A single argument needs no order annotation;
`Acknowledge`, `Confirm` and `AddComment` use the OPC 10000-9 order `EventId`,
`Comment`. Other multi-member schemas without ordering fail with
`MethodArgumentOrderAmbiguous`. An order that does not list every member exactly
once, or a schema that is not a JSON object, fails with
`MethodArgumentSchemaInvalid`. The authored schema remains in residue for
diagnostic and preservation purposes.

<a id="component-template-declarations"></a>

## ReferenceTypes and relations (Sections 5.1.2, 5.3 and 6.2)

The readable mapping carries some References structurally — containment as
affordances and `uav:hasComponent` / `uav:componentOf`, the type hierarchy as
`tm:extends`, the type definition as a `ua:HasTypeDefinition` link, the
modelling rule as `uav:modellingRule`, the event source as an event affordance
and a DataType's encodings as `uav:defaultEncodingId`. Section 6.2 says a
Reference is a single relation and a document shall not be read as declaring
two, so none of those is written a second time.

**NodeSet to WoT.** Every *other* Reference — a companion model's own
ReferenceType, `ua:HasInterface`, `ua:Organizes` — is written as a typed link:
the ReferenceType's compact model name in `rel`, its portable
`ExpandedNodeId` in `uav:refId`, and the target's own BrowseName in
`uav:refName` where the NodeSet holds the target. A reference that runs inverse
is written under the ReferenceType's **InverseName**, which states the
direction. The compact name comes from the NodeSet itself, in order of
specificity: its own `UAReferenceType` declarations (the only place an
InverseName and the Symmetric flag are stated), its `<Aliases>` table, then the
standard base-namespace names. A ReferenceType none of the three names, and the
inverse direction of one that declares no InverseName, are reported
(`ModelConceptUnresolved`) rather than written under a substitute relation: a
link whose `rel` named a different ReferenceType, or whose direction was
silently reversed, would read as a fact the source never stated.

A document that projects a ReferenceType Node itself additionally carries
`uav:inverseName` and `uav:symmetric`, so a set of documents describes a
companion model's relations completely enough to convert back.

**WoT to NodeSet.** See the ReferenceType rows of the defaults table above, and
[Resolving a relation: companion ReferenceTypes](WotBindings.md#resolving-a-relation-companion-referencetypes)
for how a `rel` and a `uav:refId` are resolved against the Section 5.1.5 local
context.

### `uav:componentOf` and its `ua:ComponentOf` alias

Section 9.1 spells the parent-placement relation `uav:componentOf` and declares `ua:ComponentOf` as an alias of it. Both
spellings are accepted wherever the relation is read, and they are treated as
the same term rather than as a term and a lookalike: the alias reads as a
compact model name whose local part is the InverseName of `HasComponent`, so it
is intercepted as a binding term instead of being realized a second time as a
generic inverse typed link.

This implementation writes `uav:componentOf` and accepts but does not emit the
alias, keeping one relation in one spelling on output.

### Projection documents and the OPC 10100-1 v1.02 asset surface

Two neighbouring subjects are documented elsewhere so they are stated once:

- A **projection document** combines source selections with complete local
  affordance definitions; OPC 10101-2 closes the set of members it may annotate
  beside a source-selection `wot:ref`. See
  [Projection documents and the View NodeClass](WotCon.md#124-projection-documents-and-the-view-nodeclass).
- The **OPC 10100-1 v1.02 asset surface** (`CreateAsset`, `WoTFile` upload, the
  `AssetRegistry` POCO reader) is a separate code path governed by that
  specification. Nothing on this page describes it. See
  [The 1.02 asset surface](WotCon.md#126-the-102-asset-surface).
