<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Declarative address-space build, instance hooks and one editor (2.1)

Option 6 of the node manager redesign (issue
[#4735](https://github.com/OPCFoundation/UA-.NETStandard/issues/4735)),
stacked on route-once dispatch (#5275) and value sources (#5278).

## Problem

A node manager reaches its address space through several overlapping paths:

| Concern | Paths in 2.0 / early 2.1 |
| --- | --- |
| Loading predefined nodes | three `LoadPredefinedNodesAsync` overloads (resource, collection, collection+external references), each a virtual a subclass may override, plus `CreateAddressSpaceAsync` overrides that call them in their own order |
| Turning a passive node into an active one | `AddBehaviourToPredefinedNodeAsync` (one switch per manager over every node), overrides of `AddPredefinedNodeAsync`, `ReplacePredefinedInstanceSubtypeAsync` |
| Fluent / generated build | `CreateAddressSpaceAsync` emitted by the generator: `LoadPredefinedNodesAsync` -> `GetIndexOrAppend` -> builder -> `ConfigureAsync` -> `Configure` partials -> `RegisterAuthoredNodesAsync` -> `CompleteConfigureAsync` -> `SealConfigurationAsync`; hand-written fluent managers repeat the sequence or override `CreateAddressSpaceAsync` |
| Runtime add | `AddPredefinedNodeAsync` (4 overloads), `AddPredefinedNodeSynchronously`, `IAsyncNodeManager.AddNode`, `CreateNodeAsync`, `AddNodeAsync(ServerSystemContext, ...)`, `ILocalAddressSpace.AddOrUpdateNodeAsync`, the AddNodes service |
| Runtime remove | `DeleteNodeAsync` (2 public overloads), `RemovePredefinedNodeAsync` (virtual), `ILocalAddressSpace.RemoveNodeAsync`, the DeleteNodes service |
| References | `AddReferenceFromNodeAsync`, `AddExternalReferenceAsync`, `AddExternalReference` (dictionary), the AddReferences/DeleteReferences services |
| Namespace indexes | manager constructor, `SetNamespaces`, `SetNamespaceIndexes`, the `NamespaceUris` setter, the generated `GetIndexOrAppend` |

Each runtime path differs in whether it assigns NodeIds, runs behaviour
replacement, publishes references to other managers, emits a model change
event or tells the fluent dispatcher.

## Target shape

```text
DefineAddressSpace(AddressSpaceDefinitionBuilder)   describe (sync, no I/O)
        |  Build()
        v
AddressSpaceDefinition (immutable)                   what: sources, hooks, bindings, steps
        |  CreateAddressSpaceAsync  (host, one call, not virtual)
        v
activation                                           namespaces -> sources (+ instance hooks)
        |                                            -> configure steps -> node hooks/bindings
        |                                            -> references -> seal -> activated steps
        v
IAddressSpaceEditor (NodeManager.AddressSpace)       every later add / remove / reference change
```

### `AddressSpaceDefinition`

Immutable, built once per manager instance from
`protected virtual void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)`.
Overrides call `base.DefineAddressSpace(definition)` first. The builder is
mutable and is frozen by `Build()`; the definition exposes read-only lists.

| Member | Content |
| --- | --- |
| `NamespaceUris` | the manager's namespaces, in order (copied from the manager) |
| `NodeSources` | ordered `NodeSource`s: `NodeSource.FromFactory(Func<ISystemContext, NodeStateCollection>)` (generated `Add{Ns}`), `NodeSource.FromResource(Assembly, string)` (`.uanodes` / NodeSet resource), `NodeSource.FromAsyncFactory(...)` |
| `InstanceHooks` | ordered `InstanceHookRegistration`s (see below) |
| `NodeHooks` | ordered hooks keyed by a single NodeId; `BindValue`, `BindMethod` and `UseMiddleware` are node hooks |
| `ConfigureSteps` | ordered async steps that run against the indexed address space with the editor (fluent `Configure` runs as one) |
| `ActivatedSteps` | ordered async steps that run after the seal |

The definition describes; it holds no node instances. Node objects are created
by the sources at activation, so one definition could activate twice (a
reload creates a new manager instance and therefore a new definition today).

Builder surface:

```csharp
protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
{
    base.DefineAddressSpace(definition);
    definition
        .AddNodes(context => new NodeStateCollection().AddBoiler(context))
        .OnInstanceOf<BoilerState>(ObjectTypeIds.BoilerType,
            (ctx, boiler) => StartSimulationAsync(ctx.SystemContext, boiler, ctx.CancellationToken),
            create: parent => new BoilerState(parent))
        .OnNode<MethodState>(MethodIds.Server_ResendData, (ctx, m) => m.OnCall = OnResendData)
        .BindValue(VariableIds.Foo, VariableValueSource.Callback(read, write))
        .BindMethod(MethodIds.Bar, handler)
        .UseMiddleware(VariableIds.Baz, middleware)
        .Configure(async (activation, ct) => await activation.Editor.AddNodeAsync(folder, ct))
        .OnActivated((activation, ct) => StartTimersAsync(ct));
}
```

Type and node ids are `ExpandedNodeId` or `NodeId`. An `ExpandedNodeId` with a
namespace URI resolves against the server namespace table when the hook is
compiled at activation, so definitions do not need indexes.

### Activation (`CreateAddressSpaceAsync`)

`AsyncCustomNodeManager.CreateAddressSpaceAsync` is no longer virtual. It:

1. builds the definition (once; `Definition` returns it afterwards);
2. **binds namespaces** - `BindNamespaces` is the one method that calls
   `NamespaceTable.GetIndexOrAppend` for the manager's URIs, caches the indexes
   and rebases the NodeId factory. The constructor calls it too (lazily, through
   the same method) because routing and the NodeId factory need the indexes
   before activation; `SetNamespaces`, `SetNamespaceIndexes`, the
   `NamespaceUris` setter and the generated `GetIndexOrAppend` are gone;
3. compiles the instance hooks on first use (resolves type ids against the
   server namespace table; a hook whose namespace is not registered is
   inactive and logged at debug level);
4. materializes every node source in order and registers each root through
   the registration pipeline (below) - the sources' type nodes are entered in
   the type tree first, so subtype matching of instance hooks sees the
   manager's own types;
5. runs the configure steps in registration order. A fluent manager's base
   class registers its `ConfigureAsync` pass first; the generated
   `Configure` partials follow (as a `ConfigureFluent` step), then the steps
   of overrides. Configure steps may use `activation.Editor`;
6. completes authoring (fluent: registers the builder's authored nodes and
   NodeSet imports);
7. applies the node hooks and bindings, in registration order; a node hook
   whose node is not in the address space fails activation with
   `BadConfigurationError` (fail closed) unless registered `optional: true`.
   They run after the configure steps so they can target nodes the fluent
   configuration created;
8. publishes references to nodes of other managers into the host's
   `externalReferences` (the reverse-reference pass);
9. seals (fluent: no more graph authoring, `OnNodeAdded` replay, simulations
   and staged notifiers start);
10. runs the activated steps (only when every earlier step succeeded); the
    editor is in runtime mode from here (`IsActivatingAddressSpace` is false).

The host still calls `CreateAddressSpaceAsync` once per manager; nothing else is
needed. A failure in any step propagates; the lifecycle's existing abort path
disposes the candidate manager.

### Registration pipeline (shared by activation and the editor)

One recursive pipeline registers a subtree, for every caller:

1. assign / repair instance NodeIds (`PrepareInstanceNodeIdsForRegistration`),
   complete the create lifecycle;
2. **run the instance hooks** for the node (pre-order: a parent's hooks run
   before its children are visited, so a replaced parent's children are the
   ones visited);
3. index the node (NodeId policy, type tree, root notifiers, permission caches);
4. recurse into the children;
5. raise `OnPredefinedNodeAdded` (children before parent, as before) and the
   fluent `NotifyNodeAdded` once the builder is sealed;
6. (async only) resolve monitored-item sources other managers left pending.

### Instance hooks

```csharp
public delegate ValueTask InstanceHook<in TState>(InstanceHookContext context, TState instance)
    where TState : NodeState;

definition.OnInstanceOf<TState>(ExpandedNodeId typeDefinitionId, InstanceHook<TState> hook,
    Func<NodeState?, TState>? create = null, bool includeSubtypes = true);
definition.OnInstanceOf<TState>(ExpandedNodeId typeDefinitionId, Action<InstanceHookContext, TState> hook, ...);
```

Semantics:

- **Match**: a `BaseInstanceState` that is not part of the type hierarchy
  (instance declarations inside types are not instances) whose
  `TypeDefinitionId` equals the hook's type, or - with `includeSubtypes`
  (default) - is a subtype of it in the server type tree.
- **When**: at activation for every node a source produced (build-time), and
  for every node added later through the editor or the AddNodes service
  (runtime). `InstanceHookContext.IsActivation` tells them apart.
- **Upgrade**: when the matched node is not a `TState`, `create(parent)` builds
  the active node, which is initialized from the passive one
  (`NodeState.Create(context, source)`) and swapped into the parent
  (`ReplaceChild`); later hooks and indexing see the replacement. Without
  `create` a mismatch fails the registration with `BadConfigurationError`.
- **Order**: per node, hooks run in registration order (base class hooks
  first, because overrides call `base.DefineAddressSpace` first); nodes run
  pre-order. A hook sees its node with its final NodeId and its children, not
  yet indexed.
- **Restrictions**: a hook may change the node and its subtree (bind sources,
  `OnCall`, middleware, add children); it must not call the editor (re-entrant
  edits throw `InvalidOperationException`; the subtree is indexed right after
  the hook). Hooks are async; the synchronous `IAddressSpaceEditor.AddNode`
  fails with `BadConfigurationError` when a hook does not complete synchronously.
- `OnNode<TState>(nodeId, hook)` is the single-node variant; it runs in step 7
  of activation (once), after the node and its children are indexed, and is
  not re-run for runtime adds. A node hook that adds children must therefore
  be an instance hook instead (children added after indexing are not
  registered).

### `IAddressSpaceEditor`

`AsyncCustomNodeManager.AddressSpace` (also handed to configure steps as
`activation.Editor`). The only way to change a manager's address space after
(and during) activation; the node-management services and `ILocalAddressSpace`
are adapters over the same core.

```csharp
public interface IAddressSpaceEditor
{
    NodeState? Find(NodeId nodeId);
    ValueTask<NodeState> AddNodeAsync(NodeState node, CancellationToken ct = default);
    ValueTask<NodeState> AddNodeAsync(NodeState node, AddNodeOptions options, CancellationToken ct = default);
    NodeState AddNode(NodeState node, AddNodeOptions? options = null);            // sync hooks only
    ValueTask<NodeId> CreateInstanceAsync(NodeId parentId, NodeId referenceTypeId,
        QualifiedName browseName, BaseInstanceState instance, CancellationToken ct = default);
    ValueTask<bool> RemoveNodeAsync(NodeId nodeId, CancellationToken ct = default);
    ValueTask<bool> RemoveNodeAsync(NodeId nodeId, RemoveNodeOptions options, CancellationToken ct = default);
    ValueTask<bool> RemoveNodeAsync(NodeState node, RemoveNodeOptions? options = null,
        CancellationToken ct = default);                                       // only while indexed
    ValueTask<BaseInstanceState> ReplaceInstanceAsync(BaseInstanceState existing, BaseInstanceState replacement,
        ReplaceInstanceOptions? options = null, CancellationToken ct = default);
    ValueTask AddReferenceAsync(NodeId sourceId, NodeId referenceTypeId, bool isInverse,
        NodeId targetId, CancellationToken ct = default);
    ValueTask<bool> RemoveReferenceAsync(NodeId sourceId, NodeId referenceTypeId, bool isInverse,
        NodeId targetId, CancellationToken ct = default);
}
```

`AddNodeOptions`: `ParentId` + `ReferenceTypeId` (attach under a parent of this
or another manager), `NodeIds` (`Preserve` keeps the caller's ids and repairs
only missing/colliding ones - the old `AddPredefinedNodeAsync`; `Assign` runs
`AssignNodeIds` - the old `AddNodeAsync`), `EmitModelChange` (`false`
suppresses the event; `null` and `true` follow `ModelChangeEmissionEnabled`).

A node manager is found by capability: `AsyncCustomNodeManager` implements
`IAddressSpaceEditorProvider` (replacing `IPredefinedNodeSubtypeReplacer`), so
`server.FindNodeManagers<IAddressSpaceEditorProvider>()` plus
`AddressSpace.Find(nodeId)` locates the owner of a node to edit.

Contract, for every operation:

- **Consistency**: the subtree runs the registration pipeline (hooks
  included); the parent's forward reference is added (locally, or through the
  owning manager's `AddReferencesAsync` - during activation it is staged into
  the host's `externalReferences`); the parent's component cache is refreshed;
  removal releases monitored items (final values first), root notifiers, NodeId
  reservations and references other managers hold, exactly as `DeleteNodes`
  does.
- **Model change events**: emitted after activation when
  `ModelChangeEmissionEnabled` and the operation does not pass
  `EmitModelChange = false`; never during activation (no client can have seen
  the old state). This is a change for runtime callers of the removed
  `AddPredefinedNodeAsync`, which emitted none: code that publishes its own
  batched model change (MachineTool inventories and topology) passes
  `EmitModelChange = false`.
- **Fluent**: `NotifyNodeAdded` / `NotifyNodeRemoved` reach the fluent
  dispatcher for every editor operation once the builder is sealed.
- **Concurrency**: operations on one manager are serialized by an edit gate
  (`SemaphoreSlim`) held for the whole operation, so two concurrent adds under
  the same parent or an add racing a remove of its parent are ordered. The gate
  is independent of the manager's node lock and of service reads (reads see a
  node once it is indexed; the dictionary is concurrent). Calling the editor
  of any manager from inside an instance hook or `OnPredefinedNodeAdded` throws
  instead of deadlocking (two hooks that edit each other's manager would wait on
  each other). Operations on different managers do not
  share a gate. The AddNodes service takes the same gate around its NodeId and
  BrowseName checks and reservations, and leaves it before registration
  (instance hooks and the owning manager of a remote parent may await, also
  on another add); the reservations and a registration that never replaces a
  node cover the rest, and a rollback is not gated either. Removal does not hold the
  gate: it awaits `Deleted` callbacks and the cleanup in other managers, which
  may add a replacement node to this manager (the old `DeleteNodeAsync` allowed
  that too). It captures the indexed instance before its first await and
  removes only that instance; `RemoveNodeAsync(node)` additionally refuses when
  the NodeId already indexes another instance.
- **References**: `AddReferenceAsync` between two local nodes goes through the
  master when it resolves the source, so a local copy of a node another manager
  serves (a shared folder NodeId) also gets the reference on the serving copy;
  a standalone manager links both local ends. Inverse references to local
  targets are kept for nodes added at runtime too, so for example the
  certificate alarms' `Enable` Methods now appear under the inverse
  `AlwaysGeneratesEvent` references of `AuditConditionEnableEventType`.
- **Parents**: a node whose in-memory `Parent` is neither indexed locally nor
  served by any manager keeps only the in-memory link (as before; the sync
  `AddNode` keeps it for any parent it has not indexed, since it cannot ask the
  master); an explicit
  `AddNodeOptions.ParentId` that no manager serves fails with
  `BadNodeIdUnknown`. With an explicit local `ParentId` the parent's own
  child list decides whether the node is added to it: generated
  `CreateInstanceOf…(parent, …)` factories set `Parent` without adding the
  child. A missing `ReferenceTypeId` defaults to `HasComponent` in both cases,
  unless the parent already references the child explicitly (for example a
  historical configuration linked with `HasHistoricalConfiguration`).

### Removed

| Removed | Replacement |
| --- | --- |
| `LoadPredefinedNodesAsync` (3 overloads, virtual) | `definition.AddNodes` / `AddNodeSetResource` |
| `AddBehaviourToPredefinedNodeAsync` | `definition.OnInstanceOf<T>` / `OnNode<T>` / `Bind*` |
| `CreateAddressSpaceAsync` overrides | `DefineAddressSpace` + `Configure` / `OnActivated` steps |
| `AddPredefinedNodeAsync` (4 overloads), `AddPredefinedNodeSynchronously`, `IAsyncNodeManager.AddNode`, `CreateNodeAsync`, `AddNodeAsync(ServerSystemContext, ...)` | `AddressSpace.AddNodeAsync` / `AddNode` / `CreateInstanceAsync` |
| `DeleteNodeAsync(ServerSystemContext, ...)`, `RemovePredefinedNodeAsync` overrides | `AddressSpace.RemoveNodeAsync`; observers override `OnPredefinedNodeRemoved` |
| `ReplacePredefinedInstanceSubtypeAsync`, `IPredefinedNodeSubtypeReplacer` | `AddressSpace.ReplaceInstanceAsync`, `IAddressSpaceEditorProvider` |
| `AddReferenceFromNodeAsync`, `AddExternalReferenceAsync` | `AddressSpace.AddReferenceAsync` |
| `SetNamespaces`, `SetNamespaceIndexes`, `NamespaceUris` setter | constructor `namespaceUris`; `BindNamespaces` (internal) |
| `FluentNodeManagerBase`: `CreateAddressSpaceAsync` override, `CompleteConfigureAsync`, `RegisterAuthoredNodesAsync`, `SealConfigurationAsync`, `NotifyPredefinedNodeAdded`; builders created per manager in `CreateAddressSpaceAsync` overrides | the activation steps and the one activation builder (`ConfigureFluent`, `DefaultBrowseNamespaceIndex`); `ConfigureAsync` stays as the fluent seam |
| generated `CreateAddressSpaceAsync`, `LoadPredefinedNodesAsync`, `OnPredefinedNodeAdded`, `RemovePredefinedNodeAsync` overrides and the `__Find*` resolvers | generated `DefineAddressSpace` + `partial void Define(AddressSpaceDefinitionBuilder)` |

### Porting recipe

| 2.0 / early 2.1 code | 2.1 |
| --- | --- |
| `override LoadPredefinedNodesAsync(ctx, ct) => nodes` | `DefineAddressSpace`: `definition.AddNodes(ctx => nodes)` |
| `override CreateAddressSpaceAsync(ext, ct) { await base...; work(ext); }` | `DefineAddressSpace`: `base.DefineAddressSpace(definition); definition.Configure((activation, ct) => work(ct));` (needs to run after the seal: `OnActivated`) |
| `override CreateAddressSpaceAsync` that builds its own `NodeManagerBuilder` | `definition.ConfigureFluent(builder => ...)`; a different default browse namespace overrides `DefaultBrowseNamespaceIndex` |
| `override AddBehaviourToPredefinedNodeAsync` switch | `OnInstanceOf<T>(typeId, hook, includeSubtypes: false)` per type (adds children: instance hook), `OnNode<T>(nodeId, hook)` per node (wires `OnCall`, values) |
| `override AddPredefinedNodeAsync(ctx, node, registration, ct)` (observer) | `override OnPredefinedNodeAdded(ctx, node)` (every node of a subtree, children first) |
| `override RemovePredefinedNodeAsync(...)` (observer) | `override OnPredefinedNodeRemoved(ctx, node)` |
| `AddPredefinedNodeAsync(node, ct)` / `AddPredefinedNodeSynchronously(node)` | `AddressSpace.AddNodeAsync(node, ct)` / `AddressSpace.AddNode(node)` |
| `AddNodeAsync(ctx, parentId, node, ct)` | `AddressSpace.AddNodeAsync(node, new AddNodeOptions { ParentId = parentId, NodeIds = NodeIdAssignment.Assign }, ct)` |
| `CreateNodeAsync(ctx, parentId, refType, name, instance, ct)` | `AddressSpace.CreateInstanceAsync(parentId, refType, name, instance, ct)` |
| `DeleteNodeAsync(SystemContext, id, ct)` | `AddressSpace.RemoveNodeAsync(id, ct)` |
| `AddReferenceFromNodeAsync` / `AddExternalReferenceAsync` | `AddressSpace.AddReferenceAsync(source, refType, isInverse, target, ct)` |
| `NamespaceUris = [...]` / `SetNamespaces(...)` in a constructor | pass the URIs to the base constructor |

Kept: `IAsyncNodeManager.CreateAddressSpaceAsync` (the host entry),
`OnPredefinedNodeAdded` (observer), the node-management service methods on
`IAsyncNodeManager` (they now delegate to the editor core),
`ILocalAddressSpace` (an adapter whose writes go through the editor).

## Interaction with Option 5 (`romanett/nodemanager-io-monitoring`)

Option 5 changes value I/O, sampling and the manager write lock. This change
does not touch the read/write/monitoring paths. The edit gate is a separate
`SemaphoreSlim` and does not replace or nest inside the manager lock it is
redesigning. Expected textual conflicts: `AsyncCustomNodeManager.cs`
(constructor and the registration region), `FluentNodeManagerBase.cs` and
`NodeManagerTemplates.cs`.

## Open questions

1. Namespace indexes are still needed before activation (routing, NodeId
   factory in the constructor); deferring them fully needs the master to route
   by URI until activation.
2. Hooks run inside the registration of a subtree and cannot use the editor;
   a hook that needs to add nodes elsewhere would need a deferred-edit queue.
3. `OnNode` hooks and bindings are not re-applied when a node is removed and
   re-added at runtime under the same NodeId.
4. The definition is per manager instance; sharing one definition across
   reload generations (and diffing two definitions for a reload) is future
   work.
5. Sync `AddNode` exists for callers inside locks (PubSub diagnostics, asset
   add-ins); it skips the async source-resolution step like the old
   synchronous path did.
6. Managers inside `Opc.Ua.Server` whose activation materializes nodes from a
   store (alias names, network model, server configuration alarms) still stage
   references to other managers through an internal
   `AddressSpaceActivationContext.ExternalReferences`; the public editor stages
   them implicitly. Folding those helpers into `AddReferenceAsync` is a
   follow-up.
7. `RoleStateBinding` still swaps typed method proxies with the internal
   `ReplacePredefinedNode`; it should move onto the editor. (Resolved part: the
   AddNodes service now takes the edit gate around its checks and
   reservations.)
8. Resolved: an activation stages its references to other managers privately
   and hands them to the host's `externalReferences` only once sealed, so a
   failed or cancelled activation leaves neither nodes nor references. A
   rollback that fails itself is logged and the activation's own error
   propagates.
9. Resolved: `RemoveNodeAsync(NodeState node, ...)` removes only while the
   NodeId indexes that instance (the xRegistry registration manager uses it);
   every removal already removes only the instance it captured before its
   first await.
10. Some companions that need pre-registration normalisation (Vision) now use
   broad `OnInstanceOf<NodeState>(BaseObjectType/BaseVariableType)` hooks; a
   cheaper per-registration pre-hook may be warranted.
11. Reviewed: runtime adds emit a model change unless `EmitModelChange = false`.
   All 177 editor add calls were audited against 2.0 (`AddPredefinedNodeAsync`
   and the sync `AddNode` never emitted; the `AddNodeAsync` / `CreateNodeAsync`
   helpers did). Most stay silent, because `RequireNodeVersionForModelChange`
   drops the change when neither the node nor a parent of the same manager
   carries a NodeVersion. A parent owned by another manager always passes the
   filter. Sites that pass `EmitModelChange = false`, so they keep their 2.0
   behaviour:
   - adds that newly emitted: the PubSub configuration, security-group and
     push-target rebuilds (their parents belong to the ServerNodeManager), the
     Extrusion job and group registration, and the PlasticsRubber material-list
     rollback (both parents carry a NodeVersion and report their own change),
     and the Pumps re-registration in `HistorizeEventsAsync`;
   - high-rate runtime paths that are only silent because of the filter:
     per-call temporary files, per-result inference and vision results, AI jobs
     and transfers, Vision document refreshes, the Robotics per-invocation
     adds, WotCon per-source conditions, GranulateDrying errors and MachineTool
     lazy file listings.
   Removals were not changed: the 2.0 `DeleteNodeAsync` emitted as well. The
   open part is a batch scope that turns N adds of one logical change into one
   event; no audited site needs it today.
12. Configure steps run before the activation's reverse-reference pass, so a
   node they add publishes its references to other managers through the host,
   and retiring the manager later deletes those edges even when the peer had
   them before (the pass does not record ownership). Code that publishes and
   tracks its own reciprocal references (WotCon asset restore) moved to
   `OnActivated`, which matches where it ran before; an ownership-aware reverse
   pass would remove the trap.
