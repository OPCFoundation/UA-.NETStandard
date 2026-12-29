// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Declarative address-space definition, activation, instance hooks and the
    /// address-space editor.
    /// </summary>
    public partial class AsyncCustomNodeManager
    {
        /// <summary>
        /// Describes the manager's address space: node sources, instance hooks, node
        /// bindings and the steps that run during activation.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Called once, when the definition is first needed (at the latest by
        /// <see cref="CreateAddressSpaceAsync"/>). Overrides call the base
        /// implementation first so that the hooks and steps of a base class run
        /// before those of a derived class.
        /// </para>
        /// <para>
        /// The method only describes; it must not touch the address space or do I/O.
        /// Work that needs the indexed address space goes into a
        /// <see cref="AddressSpaceDefinitionBuilder.Configure"/> step.
        /// </para>
        /// </remarks>
        /// <param name="definition">The builder to describe the address space into.</param>
        protected virtual void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
        }

        /// <summary>
        /// The manager's immutable address-space definition.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// <see cref="DefineAddressSpace"/> reads the definition while building it.
        /// </exception>
        public AddressSpaceDefinition Definition
        {
            get
            {
                AddressSpaceDefinition? definition = Volatile.Read(ref m_definition);
                if (definition != null)
                {
                    return definition;
                }
                lock (m_definitionLock)
                {
                    if (m_definition != null)
                    {
                        return m_definition;
                    }
                    if (m_definingAddressSpace)
                    {
                        throw new InvalidOperationException(
                            "The address space definition is read while it is being defined.");
                    }
                    m_definingAddressSpace = true;
                    try
                    {
                        var builder = new AddressSpaceDefinitionBuilder(NamespaceUris);
                        DefineAddressSpace(builder);
                        definition = builder.Build();
                    }
                    finally
                    {
                        m_definingAddressSpace = false;
                    }
                    Volatile.Write(ref m_definition, definition);
                    return definition;
                }
            }
        }

        /// <summary>
        /// The definition when it was built already, else <c>null</c>.
        /// </summary>
        private AddressSpaceDefinition? BuiltDefinition => Volatile.Read(ref m_definition);

        /// <summary>
        /// The editor through which nodes and references are added and removed at
        /// runtime (and by the configure steps of the activation).
        /// </summary>
        public IAddressSpaceEditor AddressSpace => m_editor ??= new AddressSpaceEditor(this);

        /// <summary>
        /// Whether the manager is activating its definition and is not sealed yet. The activated
        /// steps edit the address space as at runtime, so they run with <c>false</c>.
        /// </summary>
        internal bool IsActivatingAddressSpace =>
            Volatile.Read(ref m_activationExternalReferences) != null && !Volatile.Read(ref m_activationSealed);

        /// <summary>
        /// The external references dictionary of the running activation, including its activated
        /// steps, or <c>null</c>.
        /// </summary>
        internal IDictionary<NodeId, IList<IReference>>? ActivationExternalReferences =>
            Volatile.Read(ref m_activationExternalReferences);

        /// <summary>
        /// Activates the manager's <see cref="Definition"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The steps, in order: bind the namespaces; register the nodes of every
        /// node source (types first, so instance hooks can match subtypes), running
        /// the instance hooks; run the configure steps; complete authored nodes and
        /// imports; run the node hooks and bindings; publish references to nodes of
        /// other managers into <paramref name="externalReferences"/>; seal; run the
        /// activated steps.
        /// </para>
        /// <para>
        /// When a step fails or is cancelled, the deactivating steps run and every node the
        /// activation indexed is removed again before the exception propagates.
        /// </para>
        /// <para>
        /// The host calls this once per manager. It is not virtual: a manager
        /// changes what is activated through
        /// <see cref="DefineAddressSpace(AddressSpaceDefinitionBuilder)"/>.
        /// </para>
        /// </remarks>
        /// <param name="externalReferences">
        /// Receives the references to add to nodes of other managers; the host
        /// publishes them once every manager is activated.
        /// </param>
        /// <param name="cancellationToken">Cancels activation.</param>
        /// <exception cref="ArgumentNullException"><paramref name="externalReferences"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The manager is already activating.</exception>
        public async ValueTask CreateAddressSpaceAsync(
            ExternalReferences externalReferences,
            CancellationToken cancellationToken = default)
        {
            if (externalReferences == null)
            {
                throw new ArgumentNullException(nameof(externalReferences));
            }

            AddressSpaceDefinition definition = Definition;
            BindNamespaces();
            m_compiledInstanceHooks = null;

            // references to other managers are staged privately and handed to the host
            // only once every step succeeded, so a failed or cancelled activation leaves no
            // reference to a node it rolled back.
            var staged = new Dictionary<NodeId, IList<IReference>>();
            if (Interlocked.CompareExchange(ref m_activationExternalReferences, staged, null) != null)
            {
                throw new InvalidOperationException("The address space is already being activated.");
            }

            if (definition.DeactivatingSteps.Count > 0)
            {
                Volatile.Write(ref m_deactivationStarted, 0);
                Volatile.Write(
                    ref m_deactivation,
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            var activation = new AddressSpaceActivationContext(this, definition);
            var provisionalTypes = new List<ProvisionalType>();
            try
            {
                ServerSystemContext context = SystemContext;

                // 1. node sources: every root of every source, types registered first.
                var roots = new List<NodeState>();
                for (int ii = 0; ii < definition.NodeSources.Count; ii++)
                {
                    NodeStateCollection nodes = await definition.NodeSources[ii]
                        .LoadAsync(context, cancellationToken)
                        .ConfigureAwait(false);
                    roots.AddRange(nodes);
                }
                await RegisterSourceTypesAsync(roots, provisionalTypes, cancellationToken).ConfigureAwait(false);
                for (int ii = 0; ii < roots.Count; ii++)
                {
                    await RegisterSubtreeAsync(
                        context,
                        roots[ii],
                        PredefinedNodeRegistration.TopLevel,
                        cancellationToken).ConfigureAwait(false);
                }

                // 2. configure steps.
                for (int ii = 0; ii < definition.ConfigureSteps.Count; ii++)
                {
                    await definition.ConfigureSteps[ii](activation, cancellationToken).ConfigureAwait(false);
                }

                // 3. authored nodes and imports (fluent).
                await OnCompleteAuthoringAsync(staged, cancellationToken).ConfigureAwait(false);

                // 4. node hooks and bindings.
                await ApplyNodeHooksAsync(definition, cancellationToken).ConfigureAwait(false);

                // 5. references to nodes of other managers.
                await AddReverseReferencesAsync(staged, cancellationToken).ConfigureAwait(false);

                // 6. seal.
                await OnSealAddressSpaceAsync(cancellationToken).ConfigureAwait(false);

                // 7. activated steps: they edit the address space as at runtime, but the
                // references to other managers stay staged until the last step succeeded.
                Volatile.Write(ref m_activationSealed, true);
                for (int ii = 0; ii < definition.ActivatedSteps.Count; ii++)
                {
                    await definition.ActivatedSteps[ii](activation, cancellationToken).ConfigureAwait(false);
                }

                CommitStagedReferences(staged, externalReferences.Map);
            }
            catch (Exception activationError)
            {
                // roll back: a failed or cancelled activation leaves no node indexed. A
                // failing rollback must not hide the activation's own error; the failures of
                // the deactivating steps are logged where they occur.
                try
                {
                    await DeactivateAsync().ConfigureAwait(false);
                    try
                    {
                        await ReleaseSealedAddressSpaceAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        try
                        {
                            await DeletePredefinedNodesAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                        finally
                        {
                            UndoProvisionalTypes(provisionalTypes);
                        }
                    }
                }
                catch (Exception rollbackError)
                {
                    m_logger.ActivationRollbackFailed(rollbackError, GetType().Name, activationError.Message);
                }
                throw;
            }
            finally
            {
                Volatile.Write(ref m_activationExternalReferences, null);
                Volatile.Write(ref m_activationSealed, false);
            }
        }

        /// <summary>
        /// Whether the definition has steps for the ready server, which makes the manager take
        /// part in the readiness the lifecycle awaits.
        /// </summary>
        internal bool HasServerReadySteps => Definition.ServerReadySteps.Count > 0;

        /// <summary>
        /// Runs the steps the definition adds with
        /// <see cref="AddressSpaceDefinitionBuilder.OnServerReady"/>, in registration order.
        /// </summary>
        /// <remarks>
        /// <c>StandardServer</c> does this itself. Only a host that initializes the managers on its
        /// own calls it, once the subsystems of the server are ready. A call after a failure
        /// continues with the step that failed. Do not call it concurrently.
        /// </remarks>
        /// <param name="cancellationToken">Cancels the steps that have not completed.</param>
        public ValueTask RunServerReadyStepsAsync(CancellationToken cancellationToken = default)
        {
            return RunServerReadyStepsAsync(null, cancellationToken);
        }

        /// <summary>
        /// Runs the steps for the ready server with the admission of the lifecycle.
        /// </summary>
        internal async ValueTask RunServerReadyStepsAsync(
            NodeManagerReadinessContext? readiness,
            CancellationToken cancellationToken)
        {
            AddressSpaceDefinition definition = Definition;
            if (m_completedServerReadySteps == definition.ServerReadySteps.Count)
            {
                return;
            }
            await CompleteDeferredConfigurationAsync(cancellationToken).ConfigureAwait(false);
            var activation = new AddressSpaceActivationContext(this, definition, readiness);
            while (m_completedServerReadySteps < definition.ServerReadySteps.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await definition.ServerReadySteps[m_completedServerReadySteps](activation, cancellationToken)
                    .ConfigureAwait(false);
                m_completedServerReadySteps++;
            }
        }

        /// <summary>
        /// Completes the configuration the manager deferred to the ready server, unless the host
        /// did so already. The fluent base completes its published configuration here.
        /// </summary>
        private protected virtual ValueTask CompleteDeferredConfigurationAsync(CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// Runs the deactivating steps of the definition while the nodes still exist, once per
        /// activation. A concurrent caller waits for them.
        /// </summary>
        /// <returns>The failures of the steps this call ran.</returns>
        private protected async ValueTask<List<Exception>> DeactivateAsync()
        {
            var failures = new List<Exception>();
            TaskCompletionSource<bool>? deactivation = Volatile.Read(ref m_deactivation);
            if (deactivation == null)
            {
                return failures;
            }
            if (Interlocked.Exchange(ref m_deactivationStarted, 1) != 0)
            {
                await deactivation.Task.ConfigureAwait(false);
                return failures;
            }
            // the steps can use the manager, also when its disposal begins meanwhile and waits for them.
            using NodeManagerOperation operation = BeginTeardownOperation();
            try
            {
                await RunReleaseStepsAsync(Definition.DeactivatingSteps, failures).ConfigureAwait(false);
            }
            finally
            {
                deactivation.TrySetResult(true);
            }
            return failures;
        }

        /// <summary>
        /// Hands the references a sealed activation staged to the set of the host.
        /// </summary>
        private void CommitStagedReferences(
            Dictionary<NodeId, IList<IReference>> staged,
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            lock (staged)
            {
                // an edit from now on publishes its references itself.
                Volatile.Write(ref m_activationExternalReferences, null);
                foreach (KeyValuePair<NodeId, IList<IReference>> entry in staged)
                {
                    if (entry.Value.Count == 0)
                    {
                        continue;
                    }
                    if (!externalReferences.TryGetValue(entry.Key, out IList<IReference>? references))
                    {
                        externalReferences[entry.Key] = entry.Value;
                        continue;
                    }
                    foreach (IReference reference in entry.Value)
                    {
                        references.Add(reference);
                    }
                }
            }
        }

        /// <summary>
        /// Stages a reference from a node of another manager until every step of the running
        /// activation succeeded.
        /// </summary>
        /// <returns><c>false</c> when no activation is running; the caller publishes the reference.</returns>
        private bool TryStageReference(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            NodeId targetId)
        {
            if (Volatile.Read(ref m_activationExternalReferences) is not { } staged)
            {
                return false;
            }
            lock (staged)
            {
                if (!ReferenceEquals(Volatile.Read(ref m_activationExternalReferences), staged))
                {
                    return false;
                }
                AddExternalReference(sourceId, referenceTypeId, isInverse, targetId, staged);
                return true;
            }
        }

        /// <summary>
        /// Registers the nodes the configure steps staged outside the editor and
        /// completes pending imports. The fluent base registers its builders' authored
        /// nodes and NodeSet imports here.
        /// </summary>
        private protected virtual ValueTask OnCompleteAuthoringAsync(
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// Seals the activation. The fluent base seals its builder, replays
        /// <c>NotifyNodeAdded</c> and starts behaviors and simulations here.
        /// </summary>
        private protected virtual ValueTask OnSealAddressSpaceAsync(CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// Releases what the seal of a failed activation started, before the nodes are removed.
        /// The fluent base releases its behaviors here.
        /// </summary>
        private protected virtual ValueTask ReleaseSealedAddressSpaceAsync()
        {
            return default;
        }

        /// <summary>
        /// Raised after a node and its children were removed from the address space,
        /// for every node of the removed subtree.
        /// </summary>
        /// <remarks>
        /// An observer: keep it short and do not edit the address space from it.
        /// </remarks>
        /// <param name="context">The system context of the removal.</param>
        /// <param name="node">The removed node.</param>
        protected virtual void OnPredefinedNodeRemoved(ISystemContext context, NodeState node)
        {
        }

        /// <summary>
        /// Replaces the namespaces the manager owns after activation and binds them.
        /// For managers whose namespaces are only known at runtime (authored views);
        /// the caller registers the route with the master node manager.
        /// </summary>
        /// <param name="namespaceUris">The namespace URIs, the default first.</param>
        internal void ReplaceNamespaces(IReadOnlyList<string> namespaceUris)
        {
            m_namespaceUris = namespaceUris ?? throw new ArgumentNullException(nameof(namespaceUris));
            BindNamespaces();
        }

        /// <summary>
        /// Adds the manager's namespaces to the server namespace table and caches their
        /// indexes. The only place a manager registers its namespaces; idempotent.
        /// </summary>
        internal void BindNamespaces()
        {
            IReadOnlyList<string>? namespaceUris = m_namespaceUris;
            if (namespaceUris == null)
            {
                return;
            }

            ushort[] namespaceIndexes = new ushort[namespaceUris.Count];
            for (int ii = 0; ii < namespaceUris.Count; ii++)
            {
                namespaceIndexes[ii] = Server.NamespaceUris.GetIndexOrAppend(namespaceUris[ii]);
            }

            if (namespaceIndexes.AsSpan().SequenceEqual(m_namespaceIndexes))
            {
                return;
            }

            ushort previousDefault = DefaultNamespaceIndex;
            m_namespaceIndexes = namespaceIndexes;
            if (m_nodeIdFactory != null)
            {
                RebaseNodeIdFactory(previousDefault);
            }
        }

        /// <summary>
        /// Adds the type nodes among the source roots to the type tree before any
        /// instance is registered, so that instance hooks match subtypes the manager
        /// itself defines.
        /// </summary>
        /// <param name="roots">The source roots.</param>
        /// <param name="provisionalTypes">
        /// Receives every registration made here, for <see cref="UndoProvisionalTypes"/>.
        /// </param>
        /// <param name="cancellationToken">Cancels the registration.</param>
        private async ValueTask RegisterSourceTypesAsync(
            List<NodeState> roots,
            List<ProvisionalType> provisionalTypes,
            CancellationToken cancellationToken)
        {
            if (!Definition.HasInstanceHooks)
            {
                return;
            }

            var types = new Dictionary<NodeId, BaseTypeState>();
            foreach (NodeState root in roots)
            {
                if (root is BaseTypeState type && !type.NodeId.IsNull)
                {
                    types[type.NodeId] = type;
                }
            }

            // supertypes among the source roots are registered before their subtypes.
            var registered = new HashSet<NodeId>();
            var pending = new Stack<BaseTypeState>();
            foreach (BaseTypeState type in types.Values)
            {
                BaseTypeState? current = type;
                while (current != null && registered.Add(current.NodeId))
                {
                    pending.Push(current);
                    current = !current.SuperTypeId.IsNull &&
                        !Server.TypeTree.IsKnown(current.SuperTypeId) &&
                        types.TryGetValue(current.SuperTypeId, out BaseTypeState? superType)
                        ? superType
                        : null;
                }
                while (pending.Count > 0)
                {
                    BaseTypeState next = pending.Pop();
                    NodeId borrowedTypeId = await BorrowSuperTypeAsync(next, cancellationToken).ConfigureAwait(false);
                    try
                    {
                        RegisterSourceType(next);
                    }
                    finally
                    {
                        if (!borrowedTypeId.IsNull)
                        {
                            Server.TypeTree.ReleaseBorrowedType(borrowedTypeId);
                        }
                    }
                }
            }

            void RegisterSourceType(BaseTypeState type)
            {
                TypeTable typeTree = Server.TypeTree;
                bool existed = typeTree.IsKnown(type.NodeId);
                NodeId previousSuperTypeId = existed ? typeTree.FindSuperType(type.NodeId) : NodeId.Null;
                if (existed && previousSuperTypeId == type.SuperTypeId)
                {
                    // hooks already match the type; indexing it registers it.
                    return;
                }
                AddTypesToTypeTree(type);
                provisionalTypes.Add(new ProvisionalType(
                    type,
                    typeTree.GetRegistrationVersion(type.NodeId),
                    existed,
                    previousSuperTypeId));
            }
        }

        /// <summary>
        /// Undoes the type registrations of a failed activation whose nodes were never
        /// indexed: the rollback of the indexed nodes cannot find them. A type indexed
        /// or registered by another manager since has a newer registration and is kept.
        /// </summary>
        private void UndoProvisionalTypes(List<ProvisionalType> provisionalTypes)
        {
            TypeTable typeTree = Server.TypeTree;
            ChangePreparer.StagingServer? stagingServer = ChangePreparer.GetServer(this);
            bool wasServing = stagingServer is null ||
                (!stagingServer.IsStaging && !stagingServer.IsDetached);

            // subtypes first: they were registered after their supertypes.
            for (int ii = provisionalTypes.Count - 1; ii >= 0; ii--)
            {
                ProvisionalType provisional = provisionalTypes[ii];
                NodeId typeId = provisional.Type.NodeId;
                if (typeTree.GetRegistrationVersion(typeId) != provisional.RegistrationVersion)
                {
                    continue;
                }
                if (provisional.Existed)
                {
                    typeTree.AddSubtype(typeId, provisional.PreviousSuperTypeId);
                    continue;
                }
                MasterNodeManager.RemoveTypeRegistration(
                    Server, typeTree, typeId, provisional.RegistrationVersion, stagingServer, wasServing);
            }
        }

        /// <summary>
        /// A type registered before its node is indexed.
        /// </summary>
        private readonly record struct ProvisionalType(
            BaseTypeState Type,
            long RegistrationVersion,
            bool Existed,
            NodeId PreviousSuperTypeId);

        /// <summary>
        /// Runs the instance hooks that match <paramref name="node"/> and returns the
        /// node to register: <paramref name="node"/> or its replacement.
        /// </summary>
        private async ValueTask<NodeState> ApplyInstanceHooksAsync(
            ISystemContext context,
            NodeState node,
            CancellationToken cancellationToken)
        {
            CompiledInstanceHook[] hooks = GetCompiledInstanceHooks();
            if (hooks.Length == 0 ||
                node is not BaseInstanceState ||
                node.IsPartOfTypeHierarchy)
            {
                return node;
            }

            var hookContext = new InstanceHookContext(
                this,
                context,
                IsActivatingAddressSpace,
                cancellationToken);
            EditCallback? previous = s_editCallback.Value;
            var callback = new EditCallback(previous);
            s_editCallback.Value = callback;
            try
            {
                NodeState current = node;
                for (int ii = 0; ii < hooks.Length; ii++)
                {
                    if (current is BaseInstanceState instance && hooks[ii].Matches(Server.TypeTree, instance))
                    {
                        current = await hooks[ii].Registration
                            .Invoke(hookContext, current)
                            .ConfigureAwait(false);
                    }
                }
                return current;
            }
            finally
            {
                callback.Leave();
                s_editCallback.Value = previous;
            }
        }

        /// <summary>
        /// Synchronous form of <see cref="ApplyInstanceHooksAsync"/>: every matching
        /// hook must complete synchronously.
        /// </summary>
        /// <exception cref="ServiceResultException">A hook did not complete synchronously.</exception>
        private NodeState ApplyInstanceHooks(ISystemContext context, NodeState node)
        {
            CompiledInstanceHook[] hooks = GetCompiledInstanceHooks();
            if (hooks.Length == 0 ||
                node is not BaseInstanceState ||
                node.IsPartOfTypeHierarchy)
            {
                return node;
            }

            var hookContext = new InstanceHookContext(
                this,
                context,
                IsActivatingAddressSpace,
                CancellationToken.None);
            EditCallback? previous = s_editCallback.Value;
            var callback = new EditCallback(previous);
            s_editCallback.Value = callback;
            try
            {
                NodeState current = node;
                for (int ii = 0; ii < hooks.Length; ii++)
                {
                    if (current is not BaseInstanceState instance || !hooks[ii].Matches(Server.TypeTree, instance))
                    {
                        continue;
                    }
                    ValueTask<NodeState> pending = hooks[ii].Registration.Invoke(hookContext, current);
                    if (!pending.IsCompleted)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadConfigurationError,
                            "The instance hook for type '{0}' did not complete synchronously for node '{1}'; " +
                            "add the node with IAddressSpaceEditor.AddNodeAsync.",
                            hooks[ii].Registration.TypeDefinitionId,
                            node.NodeId);
                    }
                    current = pending.GetAwaiter().GetResult();
                }
                return current;
            }
            finally
            {
                callback.Leave();
                s_editCallback.Value = previous;
            }
        }

        private CompiledInstanceHook[] GetCompiledInstanceHooks()
        {
            CompiledInstanceHook[]? compiled = m_compiledInstanceHooks;
            if (compiled != null)
            {
                return compiled;
            }

            IReadOnlyList<InstanceHookRegistration> registrations = Definition.InstanceHooks;
            var hooks = new List<CompiledInstanceHook>(registrations.Count);
            for (int ii = 0; ii < registrations.Count; ii++)
            {
                InstanceHookRegistration registration = registrations[ii];
                NodeId typeId = ExpandedNodeId.ToNodeId(registration.TypeDefinitionId, Server.NamespaceUris);
                if (typeId.IsNull)
                {
                    if (m_logger.IsEnabled(LogLevel.Debug))
                    {
                        m_logger.LogDebug(
                            "Instance hook for type {TypeDefinitionId} is inactive: its namespace is not registered.",
                            registration.TypeDefinitionId);
                    }
                    continue;
                }
                hooks.Add(new CompiledInstanceHook(typeId, registration));
            }

            compiled = [.. hooks];
            m_compiledInstanceHooks = compiled;
            return compiled;
        }

        /// <summary>
        /// Runs the definition's node hooks and bindings.
        /// </summary>
        /// <exception cref="ServiceResultException">A required node does not exist.</exception>
        private async ValueTask ApplyNodeHooksAsync(
            AddressSpaceDefinition definition,
            CancellationToken cancellationToken)
        {
            if (definition.NodeHooks.Count == 0)
            {
                return;
            }

            var hookContext = new InstanceHookContext(this, SystemContext, true, cancellationToken);
            EditCallback? previous = s_editCallback.Value;
            var callback = new EditCallback(previous);
            s_editCallback.Value = callback;
            try
            {
                for (int ii = 0; ii < definition.NodeHooks.Count; ii++)
                {
                    NodeHookRegistration registration = definition.NodeHooks[ii];
                    NodeId nodeId = ExpandedNodeId.ToNodeId(registration.NodeId, Server.NamespaceUris);
                    NodeState? node = nodeId.IsNull ? null : Find(nodeId);
                    if (node == null)
                    {
                        if (registration.Optional)
                        {
                            continue;
                        }
                        throw ServiceResultException.Create(
                            StatusCodes.BadConfigurationError,
                            "The address space definition binds node '{0}', which the node manager {1} does not own.",
                            registration.NodeId,
                            GetType().Name);
                    }
                    await registration.Invoke(hookContext, node).ConfigureAwait(false);
                }
            }
            finally
            {
                callback.Leave();
                s_editCallback.Value = previous;
            }
        }

        /// <summary>
        /// Enters an editor operation: rejects re-entrant edits and serializes
        /// operations on this manager.
        /// </summary>
        /// <exception cref="InvalidOperationException">The call is a re-entrant edit.</exception>
        private async ValueTask<EditScope> EnterEditAsync(CancellationToken cancellationToken)
        {
            ThrowIfReentrantEdit();
            await m_editGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new EditScope(this);
        }

        private EditScope EnterEdit()
        {
            ThrowIfReentrantEdit();
            m_editGate.Wait();
            return new EditScope(this);
        }

        private void ThrowIfReentrantEdit()
        {
            // also for another manager: the callback runs inside an edit of its own manager,
            // so two callbacks that edit each other's manager would wait on each other. The
            // rule does not depend on timing: such an edit fails even when nothing competes.
            for (EditCallback? callback = s_editCallback.Value; callback != null; callback = callback.Outer)
            {
                if (callback.IsRunning)
                {
                    throw new InvalidOperationException(
                        "The address space of this or another node manager cannot be edited from an " +
                        "instance hook, a node hook, a create callback, OnPredefinedNodeAdded or a callback " +
                        "of an instance replacement; " +
                        "change the node passed to the hook, or edit after the add completed.");
                }
            }
        }

        /// <summary>
        /// Holds the edit gate.
        /// </summary>
        /// <remarks>
        /// The scope does not mark the flow as editing: an <see cref="AsyncLocal{T}"/>
        /// value set inside <see cref="EnterEditAsync"/> would be undone when it
        /// returns, and code of other managers that an edit calls (or that one of
        /// their callbacks starts) may queue an edit of its own behind the gate. The
        /// callbacks this manager runs inside an edit are marked one by one with an
        /// <see cref="EditCallbackScope"/>, the way the instance and node hooks are.
        /// </remarks>
        private readonly struct EditScope : IDisposable
        {
            public EditScope(AsyncCustomNodeManager manager)
            {
                m_manager = manager;
            }

            public void Dispose()
            {
                m_manager.m_editGate.Release();
            }

            private readonly AsyncCustomNodeManager m_manager;
        }

        /// <summary>
        /// Marks the flow as editing while this manager runs a callback inside an
        /// edit (the create lifecycle of a node it registers,
        /// <see cref="OnPredefinedNodeAdded"/>, a Fluent <c>OnNodeAdded</c>
        /// handler, the removal callbacks of an instance replacement and its
        /// <see cref="ReplaceInstanceOptions.OnReplaced"/> callback), so
        /// an edit the callback makes throws instead of waiting on the gate the
        /// outer edit holds. Create and dispose it in the same method: a value set inside
        /// an async method does not reach its caller.
        /// </summary>
        private readonly struct EditCallbackScope : IDisposable
        {
            public EditCallbackScope(EditCallback? outer)
            {
                m_callback = new EditCallback(outer);
                s_editCallback.Value = m_callback;
            }

            public void Dispose()
            {
                m_callback.Leave();
                s_editCallback.Value = m_callback.Outer;
            }

            private readonly EditCallback m_callback;
        }

        /// <summary>
        /// A callback a manager runs inside an edit, linked to the callback of the same
        /// or another manager it was started from.
        /// </summary>
        /// <remarks>
        /// Work a callback starts in the background inherits the flow: once the callback
        /// returned it no longer counts, and that work may edit the address space.
        /// </remarks>
        private sealed class EditCallback
        {
            public EditCallback(EditCallback? outer)
            {
                Outer = outer;
            }

            public EditCallback? Outer { get; }

            public bool IsRunning => !Volatile.Read(ref m_left);

            public void Leave()
            {
                Volatile.Write(ref m_left, true);
            }

            private bool m_left;
        }

        /// <summary>
        /// Drops the references an activation staged from or toward a node it removes
        /// again, so another manager gets no reference of a node removed during activation
        /// once the activation commits.
        /// </summary>
        /// <remarks>
        /// Another manager may serve the same NodeId: of the references staged from it,
        /// only those the removed node holds itself are dropped.
        /// </remarks>
        private void DiscardStagedActivationReferences(NodeState node)
        {
            if (Volatile.Read(ref m_activationExternalReferences) is not { } staged)
            {
                return;
            }
            NodeId nodeId = node.NodeId;
            lock (staged)
            {
                if (!ReferenceEquals(Volatile.Read(ref m_activationExternalReferences), staged))
                {
                    return;
                }
                foreach (KeyValuePair<NodeId, IList<IReference>> entry in staged)
                {
                    IList<IReference> references = entry.Value;
                    bool fromNode = entry.Key == nodeId;
                    for (int ii = references.Count - 1; ii >= 0; ii--)
                    {
                        IReference reference = references[ii];
                        if ((!reference.TargetId.IsAbsolute && (NodeId)reference.TargetId == nodeId) ||
                            (fromNode &&
                                node.ReferenceExists(
                                    reference.ReferenceTypeId, reference.IsInverse, reference.TargetId)))
                        {
                            references.RemoveAt(ii);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Drops the reference an activation staged for a node of another manager.
        /// </summary>
        /// <returns>Whether the reference was staged.</returns>
        private bool RemoveStagedReference(LocalReference staleReference)
        {
            if (Volatile.Read(ref m_activationExternalReferences) is not { } staged)
            {
                return false;
            }
            lock (staged)
            {
                if (!ReferenceEquals(Volatile.Read(ref m_activationExternalReferences), staged) ||
                    !staged.TryGetValue(staleReference.SourceId, out IList<IReference>? references))
                {
                    return false;
                }
                bool removed = false;
                for (int ii = references.Count - 1; ii >= 0; ii--)
                {
                    IReference reference = references[ii];
                    if (reference.ReferenceTypeId == staleReference.ReferenceTypeId &&
                        reference.IsInverse == staleReference.IsInverse &&
                        !reference.TargetId.IsAbsolute &&
                        (NodeId)reference.TargetId == staleReference.TargetId)
                    {
                        references.RemoveAt(ii);
                        removed = true;
                    }
                }
                return removed;
            }
        }

        /// <summary>
        /// An <see cref="EditScope"/> that can be left before the end of its
        /// <c>using</c> block; leaving it twice releases the gate once.
        /// </summary>
        private sealed class EditLease : IDisposable
        {
            public EditLease(EditScope scope)
            {
                m_scope = scope;
            }

            public void Dispose()
            {
                if (m_held)
                {
                    m_held = false;
                    m_scope.Dispose();
                }
            }

            private readonly EditScope m_scope;
            private bool m_held = true;
        }

        /// <summary>
        /// Adds a subtree (the core of <see cref="IAddressSpaceEditor.AddNodeAsync(NodeState, AddNodeOptions, CancellationToken)"/>).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="node"/> is <c>null</c>.</exception>
        private async ValueTask<NodeState> EditorAddNodeAsync(
            NodeState node,
            AddNodeOptions options,
            CancellationToken cancellationToken)
        {
            if (node == null)
            {
                throw new ArgumentNullException(nameof(node));
            }

            using var lease = new EditLease(await EnterEditAsync(cancellationToken).ConfigureAwait(false));
            return await EditorAddNodeCoreAsync(node, options, lease, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a subtree while the caller holds the edit gate through
        /// <paramref name="lease"/>, which a rollback leaves early.
        /// </summary>
        /// <exception cref="ServiceResultException">No node manager serves the parent.</exception>
        private async ValueTask<NodeState> EditorAddNodeCoreAsync(
            NodeState node,
            AddNodeOptions options,
            EditLease lease,
            CancellationToken cancellationToken)
        {
            ServerSystemContext context = SystemContext;
            if (!options.ParentId.IsNull &&
                !IsActivatingAddressSpace &&
                Find(options.ParentId) == null &&
                ChangePreparer.GetServer(this)?.IsStaging != true &&
                (await Server.NodeManager.GetManagerHandleAsync(options.ParentId, cancellationToken)
                    .ConfigureAwait(false)).handle is null)
            {
                // checked before anything is linked or indexed.
                throw ServiceResultException.Create(
                    StatusCodes.BadNodeIdUnknown,
                    "Cannot find parent with id: {0}",
                    options.ParentId);
            }

            if (node is not BaseInstanceState)
            {
                // the parent references such a node explicitly, by its final NodeId.
                AssignNodeIds(context, node, options);
            }
            var addition = new SubtreeAddition(node);
            (NodeState? localParent, NodeId externalParentId, NodeId referenceTypeId) =
                AttachToParent(context, node, options, addition);

            NodeState active;
            NodeId parentId;
            try
            {
                if (node is BaseInstanceState)
                {
                    AssignNodeIds(context, node, options);
                }

                active = await RegisterSubtreeAsync(
                    context,
                    node,
                    PredefinedNodeRegistration.TopLevel,
                    cancellationToken,
                    addition).ConfigureAwait(false);

                if (!externalParentId.IsNull &&
                    options.ParentId.IsNull &&
                    !IsActivatingAddressSpace &&
                    (await Server.NodeManager.GetManagerHandleAsync(externalParentId, cancellationToken)
                        .ConfigureAwait(false)).Item1 is null)
                {
                    // an in-memory parent the caller linked but no manager serves: the
                    // node keeps the in-memory link only, as before the editor.
                    externalParentId = NodeId.Null;
                }

                if (!externalParentId.IsNull)
                {
                    await PublishParentReferenceAsync(
                        externalParentId,
                        referenceTypeId,
                        active.NodeId,
                        cancellationToken).ConfigureAwait(false);
                }

                parentId = localParent?.NodeId ?? externalParentId;
                if (!parentId.IsNull)
                {
                    await RefreshParentComponentCacheAsync(parentId, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception addError)
            {
                // removal is not gated: its callbacks may edit this manager.
                lease.Dispose();
                await RollBackAdditionAsync(context, addition, addError).ConfigureAwait(false);
                throw;
            }

            RecordAddedForModelChange(context, active, parentId, options.EmitModelChange);
            return active;
        }

        /// <summary>
        /// Undoes a failed add: removes the nodes it indexed and the links it made, and
        /// keeps what was there before, also the subtree as the caller built it. A failing
        /// rollback must not hide the error of the add, so it is logged only.
        /// </summary>
        private async ValueTask RollBackAdditionAsync(
            ServerSystemContext context,
            SubtreeAddition addition,
            Exception addError)
        {
            // removing a node takes it out of its parent and drops its children.
            var links = new List<(NodeState Parent, BaseInstanceState Child)>();
            foreach ((NodeState node, NodeState? _) in addition.Indexed)
            {
                if (links.Count == 0 && node is BaseInstanceState { Parent: { } rootParent } root)
                {
                    links.Add((rootParent, root));
                }
                var children = new List<BaseInstanceState>();
                node.GetChildren(context, children);
                foreach (BaseInstanceState child in children)
                {
                    links.Add((node, child));
                }
            }

            // children first, one node at a time: what is still linked below a node is not
            // indexed, or was indexed before the add and stays.
            for (int ii = addition.Indexed.Count - 1; ii >= 0; ii--)
            {
                NodeState node = addition.Indexed[ii].Node;
                if (!ReferenceEquals(Find(node.NodeId), node))
                {
                    continue;
                }
                try
                {
                    var children = new List<BaseInstanceState>();
                    node.GetChildren(context, children);
                    foreach (BaseInstanceState child in children)
                    {
                        node.RemoveChild(child);
                    }
                    await DeleteSubtreeAsync(
                        context,
                        node.NodeId,
                        emitModelChange: false,
                        CancellationToken.None,
                        node).ConfigureAwait(false);
                }
                catch (Exception rollbackError)
                {
                    m_logger.AddRollbackFailed(rollbackError, node.NodeId, addError.Message);
                }
            }

            try
            {
                foreach ((NodeState parent, BaseInstanceState child) in links)
                {
                    RestoreChild(context, parent, child);
                }
                foreach ((NodeState _, NodeState? displaced) in addition.Indexed)
                {
                    if (displaced != null && Find(displaced.NodeId) == null)
                    {
                        IndexPredefinedNode(displaced, NodeId.Null);
                    }
                }
                addition.Unlink(context);
            }
            catch (Exception rollbackError)
            {
                m_logger.AddRollbackFailed(rollbackError, addition.Root.NodeId, addError.Message);
            }
        }

        /// <summary>
        /// Puts a child back under its parent, into the typed slot it came from if any.
        /// </summary>
        private static void RestoreChild(ISystemContext context, NodeState parent, BaseInstanceState child)
        {
            if (HasChild(context, parent, child))
            {
                return;
            }
            if (parent.FindChild(context, child.BrowseName) == null)
            {
                parent.ReplaceChild(context, child);
            }
            if (!HasChild(context, parent, child))
            {
                parent.AddChild(child);
            }
            child.Parent = parent;
        }

        private static bool HasChild(ISystemContext context, NodeState parent, BaseInstanceState child)
        {
            var children = new List<BaseInstanceState>();
            parent.GetChildren(context, children);
            return children.Exists(candidate => ReferenceEquals(candidate, child));
        }

        /// <summary>
        /// What adding a subtree changed so far, to undo exactly that when the add fails.
        /// </summary>
        internal sealed class SubtreeAddition
        {
            public SubtreeAddition(NodeState root)
            {
                Root = root;
            }

            /// <summary>
            /// The node the caller adds.
            /// </summary>
            public NodeState Root { get; }

            /// <summary>
            /// The nodes the add indexed, parents first, each with the node it displaced.
            /// </summary>
            public List<(NodeState Node, NodeState? Displaced)> Indexed { get; } = [];

            /// <summary>
            /// Records a node about to be indexed; one that is indexed already is not part
            /// of the add.
            /// </summary>
            public void RecordIndexing(NodeState node, NodeState? existing)
            {
                if (!ReferenceEquals(node, existing))
                {
                    Indexed.Add((node, existing));
                }
            }

            /// <summary>
            /// Records that an instance hook put another node in the place of a node.
            /// </summary>
            public void RecordReplacement(NodeState node, NodeState? parent, NodeState replacement)
            {
                (m_replacements ??= []).Add((node, parent, replacement));
            }

            /// <summary>
            /// Records that the add made the root a child of a node of this manager.
            /// </summary>
            public void RecordChildLink(NodeState parent)
            {
                m_linkedParent = parent;
            }

            /// <summary>
            /// Records a parent reference the add made on a node.
            /// </summary>
            public void RecordReference(NodeState node, NodeId referenceTypeId, bool isInverse, NodeId targetId)
            {
                (m_references ??= []).Add((node, referenceTypeId, isInverse, targetId));
            }

            /// <summary>
            /// Removes the links the add made and puts a node a hook replaced back in its
            /// place.
            /// </summary>
            public void Unlink(ISystemContext context)
            {
                for (int ii = (m_replacements?.Count ?? 0) - 1; ii >= 0; ii--)
                {
                    (NodeState node, NodeState? parent, NodeState replacement) = m_replacements![ii];
                    if (parent != null &&
                        node is BaseInstanceState original &&
                        replacement is BaseInstanceState current &&
                        HasChild(context, parent, current))
                    {
                        parent.RemoveChild(current);
                        RestoreChild(context, parent, original);
                    }
                }
                if (m_linkedParent != null)
                {
                    m_linkedParent.RemoveChild((BaseInstanceState)Root);
                }
                foreach ((NodeState node, NodeId typeId, bool isInverse, NodeId targetId) in m_references ?? [])
                {
                    node.RemoveReference(typeId, isInverse, targetId);
                }
            }

            private List<(NodeState Node, NodeState? Parent, NodeState Replacement)>? m_replacements;
            private List<(NodeState Node, NodeId ReferenceTypeId, bool IsInverse, NodeId TargetId)>? m_references;
            private NodeState? m_linkedParent;
        }

        /// <summary>
        /// Synchronous core of <see cref="IAddressSpaceEditor.AddNode"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="node"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The parent is owned by another manager.</exception>
        private NodeState EditorAddNode(NodeState node, AddNodeOptions options)
        {
            if (node == null)
            {
                throw new ArgumentNullException(nameof(node));
            }

            using var lease = new EditLease(EnterEdit());
            ServerSystemContext context = SystemContext;
            if (node is not BaseInstanceState)
            {
                // the parent references such a node explicitly, by its final NodeId.
                AssignNodeIds(context, node, options);
            }
            var addition = new SubtreeAddition(node);
            (NodeState? localParent, NodeId externalParentId, NodeId referenceTypeId) =
                AttachToParent(context, node, options, addition);

            NodeState active;
            try
            {
                if (!externalParentId.IsNull && !IsActivatingAddressSpace && options.ParentId.IsNull)
                {
                    // an in-memory parent the caller linked that this manager has not
                    // indexed (for example a node a builder seals later): the sync path
                    // cannot ask the master, so the node keeps the in-memory link only.
                    externalParentId = NodeId.Null;
                }
                else if (!externalParentId.IsNull && !IsActivatingAddressSpace)
                {
                    throw new InvalidOperationException(
                        "A node under a parent of another node manager must be added with AddNodeAsync.");
                }

                if (node is BaseInstanceState)
                {
                    AssignNodeIds(context, node, options);
                }

                active = RegisterSubtree(context, node, addition);
                m_localAddressSpace?.NotifyAdded(active);

                if (!externalParentId.IsNull &&
                    !TryStageReference(externalParentId, referenceTypeId, false, active.NodeId))
                {
                    throw new InvalidOperationException(
                        "The activation completed before the node was added; add it with AddNodeAsync.");
                }

                RefreshComponentCache(active.NodeId, active);
            }
            catch (Exception addError)
            {
                // removal is not gated: its callbacks may edit this manager. A callback that
                // awaits finishes the rollback in the background: the caller may hold a lock
                // the callback needs, so it is not waited for. The rollback never throws.
                lease.Dispose();
                _ = RollBackAdditionAsync(context, addition, addError).AsTask();
                throw;
            }
            RecordAddedForModelChange(context, active, localParent?.NodeId ?? externalParentId, options.EmitModelChange);
            return active;
        }

        /// <summary>
        /// Assigns the NodeIds of a subtree when the options ask for it. An instance is
        /// linked first: its identifier may derive from the parent.
        /// </summary>
        private static void AssignNodeIds(ISystemContext context, NodeState node, AddNodeOptions options)
        {
            if (options.NodeIds == NodeIdAssignment.Assign)
            {
                var mappingTable = new Dictionary<NodeId, NodeId>();
                node.AssignNodeIds(context, mappingTable);
                node.UpdateReferenceTargets(context, mappingTable);
            }
        }

        /// <summary>
        /// Links <paramref name="node"/> to the parent the options name, or detects a
        /// parent of another manager the node already points at.
        /// </summary>
        private (NodeState? LocalParent, NodeId ExternalParentId, NodeId ReferenceTypeId) AttachToParent(
            ISystemContext context,
            NodeState node,
            AddNodeOptions options,
            SubtreeAddition addition)
        {
            var instance = node as BaseInstanceState;
            NodeId referenceTypeId = !options.ReferenceTypeId.IsNull
                ? options.ReferenceTypeId
                : instance != null && !instance.ReferenceTypeId.IsNull
                    ? instance.ReferenceTypeId
                    : ReferenceTypeIds.HasComponent;

            if (options.ParentId.IsNull)
            {
                // a child linked without a reference type is not browsable from its
                // parent: default it, as the parent references of the 2.0 path did. A
                // child the parent already references explicitly (for example with
                // HasHistoricalConfiguration) keeps that reference only.
                if (instance?.Parent != null && instance.ReferenceTypeId.IsNull &&
                    !HasForwardReferenceTo(context, instance.Parent, instance.NodeId))
                {
                    instance.ReferenceTypeId = referenceTypeId;
                }

                // a parent object the caller already linked; publish the reference when
                // another manager owns it.
                if (instance?.Parent is { } linkedParent &&
                    !linkedParent.NodeId.IsNull &&
                    !ReferenceEquals(Find(linkedParent.NodeId), linkedParent))
                {
                    instance.ReferenceTypeId = referenceTypeId;
                    return (null, linkedParent.NodeId, referenceTypeId);
                }
                return (instance?.Parent, NodeId.Null, referenceTypeId);
            }

            NodeState? parent = Find(options.ParentId);
            if (instance != null)
            {
                instance.ReferenceTypeId = referenceTypeId;
            }

            if (parent != null)
            {
                if (instance != null)
                {
                    // a generated factory sets Parent without adding the child, so
                    // the parent's own child list decides.
                    if (!ReferenceEquals(parent.FindChild(context, instance.BrowseName), instance))
                    {
                        parent.AddChild(instance);
                        addition.RecordChildLink(parent);
                    }
                }
                else
                {
                    if (parent.AddReferenceIfMissing(referenceTypeId, false, node.NodeId))
                    {
                        addition.RecordReference(parent, referenceTypeId, false, node.NodeId);
                    }
                    if (node.AddReferenceIfMissing(referenceTypeId, true, parent.NodeId))
                    {
                        addition.RecordReference(node, referenceTypeId, true, parent.NodeId);
                    }
                }
                return (parent, NodeId.Null, referenceTypeId);
            }

            if (node.AddReferenceIfMissing(referenceTypeId, true, options.ParentId))
            {
                addition.RecordReference(node, referenceTypeId, true, options.ParentId);
            }
            return (null, options.ParentId, referenceTypeId);
        }

        /// <summary>
        /// Returns <c>true</c> when <paramref name="parent"/> has an explicit forward
        /// reference of any type to <paramref name="targetId"/>.
        /// </summary>
        private static bool HasForwardReferenceTo(ISystemContext context, NodeState parent, NodeId targetId)
        {
            if (targetId.IsNull)
            {
                return false;
            }

            var references = new List<IReference>();
            parent.GetReferences(context, references);
            foreach (IReference reference in references)
            {
                if (!reference.IsInverse && reference.TargetId == targetId)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Adds the forward reference from a parent owned by another manager: staged for the
        /// host until the activation and its activated steps completed, through the owner
        /// afterwards.
        /// </summary>
        private async ValueTask PublishParentReferenceAsync(
            NodeId parentId,
            NodeId referenceTypeId,
            NodeId childId,
            CancellationToken cancellationToken)
        {
            if (IsActivatingAddressSpace && TryStageReference(parentId, referenceTypeId, false, childId))
            {
                return;
            }

            NodeState child = Find(childId) ??
                throw ServiceResultException.Create(StatusCodes.BadNodeIdUnknown, "The added node is not indexed.");
            await AddReferenceFromNodeCoreAsync(
                child,
                parentId,
                referenceTypeId,
                isInverse: false,
                requireExternalSource: true,
                cancellationToken).ConfigureAwait(false);
        }

        private void RecordAddedForModelChange(
            ISystemContext context,
            NodeState node,
            NodeId parentId,
            bool? emitModelChange)
        {
            if (IsActivatingAddressSpace ||
                !(emitModelChange ?? true) ||
                !ModelChangeEmissionEnabled)
            {
                return;
            }

            ModelChangeAggregator.RecordNodeAdded(
                node.NodeId,
                (node as BaseInstanceState)?.TypeDefinitionId);
            if (!parentId.IsNull)
            {
                ModelChangeAggregator.RecordReferenceAdded(parentId);
            }
            EmitModelChange(context);
        }

        /// <summary>
        /// Creates an instance from its type under a local parent and adds it.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="instance"/> is <c>null</c>.</exception>
        /// <remarks>
        /// <paramref name="createContext"/> creates the NodeIds, so a caller can request ids
        /// through its own NodeId factory; <c>null</c> uses <see cref="SystemContext"/>.
        /// </remarks>
        /// <exception cref="ServiceResultException">The parent does not exist.</exception>
        internal async ValueTask<NodeId> EditorCreateInstanceAsync(
            NodeId parentId,
            NodeId referenceTypeId,
            QualifiedName browseName,
            BaseInstanceState instance,
            CancellationToken cancellationToken,
            ServerSystemContext? createContext = null)
        {
            if (instance == null)
            {
                throw new ArgumentNullException(nameof(instance));
            }

            // the gate is taken before the parent changes: a rejected or cancelled call
            // links nothing, and no other edit sees the unregistered child.
            using var lease = new EditLease(await EnterEditAsync(cancellationToken).ConfigureAwait(false));
            NodeState? parent = null;
            if (!parentId.IsNull)
            {
                parent = Find(parentId) ??
                    throw ServiceResultException.Create(
                        StatusCodes.BadNodeIdUnknown,
                        "Cannot find parent with id: {0}",
                        parentId);
            }

            instance.ReferenceTypeId = referenceTypeId;
            parent?.AddChild(instance);
            try
            {
                using (new EditCallbackScope(s_editCallback.Value))
                {
                    instance.Create(createContext ?? SystemContext, default, browseName, default, true);
                }

                NodeState active = await EditorAddNodeCoreAsync(
                    instance,
                    AddNodeOptions.Default,
                    lease,
                    cancellationToken).ConfigureAwait(false);
                return active.NodeId;
            }
            catch
            {
                parent?.RemoveChild(instance);
                throw;
            }
        }

        /// <summary>
        /// Removes a subtree (the core of <see cref="IAddressSpaceEditor.RemoveNodeAsync(NodeId, RemoveNodeOptions, CancellationToken)"/>).
        /// </summary>
        private ValueTask<bool> EditorRemoveNodeAsync(
            NodeId nodeId,
            RemoveNodeOptions options,
            CancellationToken cancellationToken,
            NodeState? expected = null)
        {
            // the edit gate is not held: removal awaits Deleted callbacks and other
            // managers, which may add a replacement node to this manager. The indexed
            // instance is captured synchronously and only that instance is removed.
            ThrowIfReentrantEdit();
            return DeleteSubtreeAsync(
                SystemContext,
                nodeId,
                emitModelChange: !IsActivatingAddressSpace && (options.EmitModelChange ?? true),
                cancellationToken,
                expected);
        }

        private async ValueTask<BaseInstanceState> EditorReplaceInstanceAsync(
            BaseInstanceState existing,
            BaseInstanceState replacement,
            ReplaceInstanceOptions options,
            CancellationToken cancellationToken)
        {
            using EditScope scope = await EnterEditAsync(cancellationToken).ConfigureAwait(false);
            return await ReplaceInstanceCoreAsync(
                SystemContext,
                existing,
                replacement,
                options.NewChildNodeIds,
                options.OnReplaced,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a reference between a node of this manager and any other node.
        /// </summary>
        /// <exception cref="ArgumentException">A NodeId is null.</exception>
        /// <exception cref="ServiceResultException">Neither end is owned by this manager.</exception>
        private async ValueTask EditorAddReferenceAsync(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            NodeId targetId,
            CancellationToken cancellationToken)
        {
            if (sourceId.IsNull || targetId.IsNull || referenceTypeId.IsNull)
            {
                throw new ArgumentException("The source, reference type and target are required.");
            }

            using EditScope scope = await EnterEditAsync(cancellationToken).ConfigureAwait(false);
            NodeState? source = Find(sourceId);
            NodeState? target = Find(targetId);
            if (source == null && target == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNodeIdUnknown,
                    "Neither '{0}' nor '{1}' is owned by the node manager {2}.",
                    sourceId,
                    targetId,
                    GetType().Name);
            }

            bool activating = IsActivatingAddressSpace;
            bool staging = ChangePreparer.GetServer(this)?.IsStaging == true;
            if (source != null && target != null &&
                (staging ||
                 (await Server.NodeManager.GetManagerHandleAsync(sourceId, cancellationToken)
                    .ConfigureAwait(false)).handle is not null))
            {
                if (activating && !staging && TryStageReference(sourceId, referenceTypeId, isInverse, targetId))
                {
                    // peer managers get it from the host once the activation succeeded: a
                    // failed activation must not leave a reference to a node it rolled back.
                    source.AddReferenceIfMissing(referenceTypeId, isInverse, targetId);
                    target.AddReferenceIfMissing(referenceTypeId, !isInverse, sourceId);
                    return;
                }

                // a shared source NodeId may also be served by peer managers (a local
                // copy of a folder another manager serves): the core links the local
                // ends and publishes the reference through the serving owners.
                await AddReferenceFromNodeCoreAsync(
                    target, sourceId, referenceTypeId, isInverse, requireExternalSource: false, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (source != null && target != null)
            {
                source.AddReferenceIfMissing(referenceTypeId, isInverse, targetId);
                target.AddReferenceIfMissing(referenceTypeId, !isInverse, sourceId);
            }
            else if (activating && source != null &&
                TryStageReference(targetId, referenceTypeId, !isInverse, sourceId))
            {
                // during activation the external end is staged for the host.
                source.AddReferenceIfMissing(referenceTypeId, isInverse, targetId);
            }
            else if (activating && target != null &&
                TryStageReference(sourceId, referenceTypeId, isInverse, targetId))
            {
                target.AddReferenceIfMissing(referenceTypeId, !isInverse, sourceId);
            }
            else if (target != null)
            {
                await AddReferenceFromNodeCoreAsync(
                    target, sourceId, referenceTypeId, isInverse, requireExternalSource: true, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await AddReferenceFromNodeCoreAsync(
                    source!, targetId, referenceTypeId, !isInverse, requireExternalSource: true, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!IsActivatingAddressSpace && ModelChangeEmissionEnabled)
            {
                ModelChangeAggregator.RecordReferenceAdded(source != null ? sourceId : targetId);
                EmitModelChange(SystemContext);
            }
        }

        /// <summary>
        /// Removes a reference in both directions.
        /// </summary>
        private async ValueTask<bool> EditorRemoveReferenceAsync(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            NodeId targetId,
            CancellationToken cancellationToken)
        {
            using EditScope scope = await EnterEditAsync(cancellationToken).ConfigureAwait(false);
            NodeState? source = Find(sourceId);
            NodeState? target = Find(targetId);
            bool removed = false;

            // other managers may serve either end, also when this one holds a copy of
            // both. They come first, so a failure leaves the local ends for a retry.
            if (target != null)
            {
                removed |= await RemoveServedReferenceAsync(
                    new LocalReference(sourceId, referenceTypeId, isInverse, targetId),
                    cancellationToken).ConfigureAwait(false);
            }
            if (source != null)
            {
                removed |= await RemoveServedReferenceAsync(
                    new LocalReference(targetId, referenceTypeId, !isInverse, sourceId),
                    cancellationToken).ConfigureAwait(false);
                removed |= source.RemoveReference(referenceTypeId, isInverse, targetId);
            }
            if (target != null)
            {
                removed |= target.RemoveReference(referenceTypeId, !isInverse, sourceId);
            }

            if (removed && !IsActivatingAddressSpace && ModelChangeEmissionEnabled)
            {
                ModelChangeAggregator.RecordReferenceDeleted(source != null ? sourceId : targetId);
                EmitModelChange(SystemContext);
            }
            return removed;
        }

        /// <summary>
        /// Removes a reference from the managers that serve its source, or drops it when
        /// it is only staged for publication.
        /// </summary>
        /// <returns>Whether a staged or served reference is known to have been removed.</returns>
        private async ValueTask<bool> RemoveServedReferenceAsync(
            LocalReference reference,
            CancellationToken cancellationToken)
        {
            bool unstaged = RemoveStagedReference(reference);
            ChangePreparer.StagingServer? stagingServer = ChangePreparer.GetServer(this);
            if (stagingServer?.TryDiscardStagedReference(this, reference, out bool discarded) == true)
            {
                return unstaged || discarded;
            }
            if (unstaged)
            {
                return true;
            }
            if (stagingServer?.IsDetached != true &&
                Server.TryGetManagedNodeHost() is { } managedNodes &&
                await managedNodes.TryRemoveManagedNodeReferenceAsync(this, reference, cancellationToken)
                    .ConfigureAwait(false) is { } removed)
            {
                return removed;
            }
            await Server.NodeManager.DeleteReferencesAsync(
                reference.TargetId,
                [new ReferenceNode
                {
                    ReferenceTypeId = reference.ReferenceTypeId,
                    IsInverse = !reference.IsInverse,
                    TargetId = reference.SourceId
                }],
                cancellationToken).ConfigureAwait(false);
            return false;
        }

        /// <summary>
        /// An instance hook resolved against the server namespace table.
        /// </summary>
        private sealed class CompiledInstanceHook
        {
            public CompiledInstanceHook(NodeId typeDefinitionId, InstanceHookRegistration registration)
            {
                TypeDefinitionId = typeDefinitionId;
                Registration = registration;
            }

            public NodeId TypeDefinitionId { get; }

            public InstanceHookRegistration Registration { get; }

            public bool Matches(TypeTable typeTree, BaseInstanceState instance)
            {
                NodeId typeDefinitionId = instance.TypeDefinitionId;
                if (typeDefinitionId.IsNull)
                {
                    return false;
                }
                if (typeDefinitionId == TypeDefinitionId)
                {
                    return true;
                }
                return Registration.IncludeSubtypes &&
                    typeTree.IsTypeOf(typeDefinitionId, TypeDefinitionId);
            }
        }

        /// <summary>
        /// The <see cref="IAddressSpaceEditor"/> of a manager.
        /// </summary>
        private sealed class AddressSpaceEditor : IAddressSpaceEditor
        {
            public AddressSpaceEditor(AsyncCustomNodeManager manager)
            {
                m_manager = manager;
            }

            public NodeState? Find(NodeId nodeId)
            {
                return m_manager.Find(nodeId);
            }

            public ValueTask<NodeState> AddNodeAsync(
                NodeState node,
                CancellationToken cancellationToken = default)
            {
                return m_manager.EditorAddNodeAsync(node, AddNodeOptions.Default, cancellationToken);
            }

            public ValueTask<NodeState> AddNodeAsync(
                NodeState node,
                AddNodeOptions options,
                CancellationToken cancellationToken = default)
            {
                return m_manager.EditorAddNodeAsync(node, options ?? AddNodeOptions.Default, cancellationToken);
            }

            public NodeState AddNode(NodeState node, AddNodeOptions? options = null)
            {
                return m_manager.EditorAddNode(node, options ?? AddNodeOptions.Default);
            }

            public ValueTask<NodeId> CreateInstanceAsync(
                NodeId parentId,
                NodeId referenceTypeId,
                QualifiedName browseName,
                BaseInstanceState instance,
                CancellationToken cancellationToken = default)
            {
                return m_manager.EditorCreateInstanceAsync(
                    parentId, referenceTypeId, browseName, instance, cancellationToken);
            }

            public ValueTask<bool> RemoveNodeAsync(NodeId nodeId, CancellationToken cancellationToken = default)
            {
                return m_manager.EditorRemoveNodeAsync(nodeId, RemoveNodeOptions.Default, cancellationToken);
            }

            public ValueTask<bool> RemoveNodeAsync(
                NodeId nodeId,
                RemoveNodeOptions options,
                CancellationToken cancellationToken = default)
            {
                return m_manager.EditorRemoveNodeAsync(nodeId, options ?? RemoveNodeOptions.Default, cancellationToken);
            }

            public ValueTask<bool> RemoveNodeAsync(
                NodeState node,
                RemoveNodeOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                if (node == null)
                {
                    throw new ArgumentNullException(nameof(node));
                }
                return m_manager.EditorRemoveNodeAsync(
                    node.NodeId, options ?? RemoveNodeOptions.Default, cancellationToken, node);
            }

            public ValueTask<BaseInstanceState> ReplaceInstanceAsync(
                BaseInstanceState existing,
                BaseInstanceState replacement,
                ReplaceInstanceOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                return m_manager.EditorReplaceInstanceAsync(
                    existing, replacement, options ?? ReplaceInstanceOptions.Default, cancellationToken);
            }

            public ValueTask AddReferenceAsync(
                NodeId sourceId,
                NodeId referenceTypeId,
                bool isInverse,
                NodeId targetId,
                CancellationToken cancellationToken = default)
            {
                return m_manager.EditorAddReferenceAsync(
                    sourceId, referenceTypeId, isInverse, targetId, cancellationToken);
            }

            public ValueTask<bool> RemoveReferenceAsync(
                NodeId sourceId,
                NodeId referenceTypeId,
                bool isInverse,
                NodeId targetId,
                CancellationToken cancellationToken = default)
            {
                return m_manager.EditorRemoveReferenceAsync(
                    sourceId, referenceTypeId, isInverse, targetId, cancellationToken);
            }

            private readonly AsyncCustomNodeManager m_manager;
        }

        private static readonly AsyncLocal<EditCallback?> s_editCallback = new();
        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Usage",
            "CA2213:Disposable fields should be disposed",
            Justification = "No wait handle is created; an edit may still be leaving the gate on dispose.")]
        private readonly SemaphoreSlim m_editGate = new(1, 1);
        private readonly object m_definitionLock = new();
        private AddressSpaceDefinition? m_definition;

        // set by an activation whose definition has deactivating steps; completed when they ran.
        private TaskCompletionSource<bool>? m_deactivation;
        private int m_deactivationStarted;
        private int m_completedServerReadySteps;
        private bool m_definingAddressSpace;
        private CompiledInstanceHook[]? m_compiledInstanceHooks;
        private IDictionary<NodeId, IList<IReference>>? m_activationExternalReferences;
        private bool m_activationSealed;
        private AddressSpaceEditor? m_editor;
    }
}
