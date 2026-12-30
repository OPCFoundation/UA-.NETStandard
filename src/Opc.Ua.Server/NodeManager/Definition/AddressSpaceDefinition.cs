// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A step of an <see cref="AddressSpaceDefinition"/> that runs during activation.
    /// </summary>
    /// <param name="activation">The activation the step runs in.</param>
    /// <param name="cancellationToken">Cancels activation.</param>
    public delegate ValueTask AddressSpaceActivationStep(
        AddressSpaceActivationContext activation,
        CancellationToken cancellationToken);

    /// <summary>
    /// The state of an activation handed to the steps of an
    /// <see cref="AddressSpaceDefinition"/>.
    /// </summary>
    public sealed class AddressSpaceActivationContext
    {
        internal AddressSpaceActivationContext(
            AsyncCustomNodeManager nodeManager,
            AddressSpaceDefinition definition,
            NodeManagerReadinessContext? readiness = null)
        {
            NodeManager = nodeManager;
            Definition = definition;
            Readiness = readiness;
        }

        /// <summary>
        /// The manager being activated.
        /// </summary>
        public AsyncCustomNodeManager NodeManager { get; }

        /// <summary>
        /// The definition being activated.
        /// </summary>
        public AddressSpaceDefinition Definition { get; }

        /// <summary>
        /// The manager's system context.
        /// </summary>
        public ServerSystemContext SystemContext => NodeManager.SystemContext;

        /// <summary>
        /// Lets an <see cref="AddressSpaceDefinitionBuilder.OnServerReady"/> step read the nodes of
        /// the manager through the services of the server, and publish dependent node managers,
        /// while the server still waits for the step. Not set for the other steps and in a host
        /// that runs the steps itself.
        /// </summary>
        public NodeManagerReadinessContext? Readiness { get; }

        /// <summary>
        /// The editor through which steps add, remove and link nodes. During
        /// activation references to nodes of other managers are staged and published
        /// by the host once every manager is activated.
        /// </summary>
        public IAddressSpaceEditor Editor => NodeManager.AddressSpace;

        /// <summary>
        /// The namespace indexes the manager owns, in the order of
        /// <see cref="AddressSpaceDefinition.NamespaceUris"/>.
        /// </summary>
        public IReadOnlyList<ushort> NamespaceIndexes => NodeManager.NamespaceIndexes;

        /// <summary>
        /// The references to nodes of other managers the activation stages for the
        /// host. Kept internal: steps outside the server assembly use <see cref="Editor"/>.
        /// </summary>
        internal IDictionary<NodeId, IList<IReference>> ExternalReferences =>
            NodeManager.ActivationExternalReferences ??
            throw new InvalidOperationException("The manager is not activating.");
    }

    /// <summary>
    /// Checks the filter a client requests for a data change monitored item.
    /// </summary>
    /// <param name="context">The context of the operation.</param>
    /// <param name="handle">The handle of the monitored node.</param>
    /// <param name="attributeId">The monitored attribute.</param>
    /// <param name="filter">The filter; never null.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>
    /// The status that refuses the filter, for example <c>Bad_FilterNotAllowed</c>, or
    /// <c>Good</c> to let the server validate it.
    /// </returns>
    public delegate ValueTask<StatusCode> MonitoringFilterValidator(
        ServerSystemContext context,
        NodeHandle handle,
        uint attributeId,
        ExtensionObject filter,
        CancellationToken cancellationToken);

    /// <summary>
    /// The immutable description of a node manager's address space: where its
    /// predefined nodes come from, the hooks that turn them into active nodes, and the
    /// steps that run once they are indexed.
    /// </summary>
    /// <remarks>
    /// A manager describes it in
    /// <see cref="AsyncCustomNodeManager.DefineAddressSpace(AddressSpaceDefinitionBuilder)"/>;
    /// the host activates it in one step with
    /// <see cref="IAsyncNodeManager.CreateAddressSpaceAsync"/>. The instance hooks keep
    /// applying to nodes added at runtime through the
    /// <see cref="IAddressSpaceEditor"/>.
    /// </remarks>
    public sealed class AddressSpaceDefinition
    {
        internal AddressSpaceDefinition(
            string[] namespaceUris,
            NodeSource[] nodeSources,
            InstanceHookRegistration[] instanceHooks,
            NodeHookRegistration[] nodeHooks,
            AddressSpaceActivationStep[] configureSteps,
            AddressSpaceActivationStep[] activatedSteps,
            ArrayOf<NodeManagerObserver> observers,
            IHistorianProvider? historian)
        {
            Observers = observers;
            Historian = historian;
            NamespaceUris = namespaceUris;
            NodeSources = nodeSources;
            InstanceHooks = instanceHooks;
            NodeHooks = nodeHooks;
            ConfigureSteps = configureSteps;
            ActivatedSteps = activatedSteps;
        }

        /// <summary>
        /// An empty definition.
        /// </summary>
        public static AddressSpaceDefinition Empty { get; } =
            new([], [], [], [], [], [], [], null);

        /// <summary>
        /// The namespaces the manager owns, in order. The first is the manager's
        /// default namespace.
        /// </summary>
        public IReadOnlyList<string> NamespaceUris { get; }

        /// <summary>
        /// The node sources, registered in order.
        /// </summary>
        public IReadOnlyList<NodeSource> NodeSources { get; }

        /// <summary>
        /// The instance hooks, in registration order.
        /// </summary>
        public IReadOnlyList<InstanceHookRegistration> InstanceHooks { get; }

        /// <summary>
        /// The hooks and bindings for single nodes, in registration order.
        /// </summary>
        public IReadOnlyList<NodeHookRegistration> NodeHooks { get; }

        /// <summary>
        /// The steps that run once the predefined nodes are indexed, before the
        /// references to other managers are published and the manager is sealed.
        /// </summary>
        public IReadOnlyList<AddressSpaceActivationStep> ConfigureSteps { get; }

        /// <summary>
        /// The steps that run after the manager is sealed.
        /// </summary>
        public IReadOnlyList<AddressSpaceActivationStep> ActivatedSteps { get; }

        /// <summary>
        /// The observers of the manager's monitoring and session events, in registration order.
        /// </summary>
        public ArrayOf<NodeManagerObserver> Observers { get; }

        /// <summary>
        /// The historian of the manager's historizing nodes, or null when none is set or it is
        /// selected per node.
        /// </summary>
        public IHistorianProvider? Historian { get; }

        /// <summary>
        /// Whether clients may add and delete nodes and references of the manager.
        /// </summary>
        public bool AllowsNodeManagement { get; internal init; }

        /// <summary>
        /// Selects the historian of a node, or null to use the server's historian registry.
        /// </summary>
        internal Func<NodeState, IHistorianProvider?>? HistorianSelector { get; init; }

        /// <summary>
        /// The checks of the filters of monitored items, in registration order.
        /// </summary>
        internal IReadOnlyList<MonitoringFilterValidator> FilterValidators { get; init; } = [];

        /// <summary>
        /// The steps that release what the manager owns, in registration order.
        /// </summary>
        internal IReadOnlyList<Func<ValueTask>> DisposeSteps { get; init; } = [];

        /// <summary>
        /// The steps that stop what the manager runs, in registration order.
        /// </summary>
        internal IReadOnlyList<Func<ValueTask>> DeactivatingSteps { get; init; } = [];

        /// <summary>
        /// The steps that run once the manager is published and the server is ready, in
        /// registration order.
        /// </summary>
        internal IReadOnlyList<AddressSpaceActivationStep> ServerReadySteps { get; init; } = [];

        /// <summary>
        /// Whether any instance hook is registered.
        /// </summary>
        internal bool HasInstanceHooks => InstanceHooks.Count > 0;
    }

    /// <summary>
    /// Collects an <see cref="AddressSpaceDefinition"/>.
    /// </summary>
    public sealed class AddressSpaceDefinitionBuilder
    {
        /// <summary>
        /// Creates a builder for a manager that owns <paramref name="namespaceUris"/>.
        /// </summary>
        /// <param name="namespaceUris">The namespaces the manager owns.</param>
        public AddressSpaceDefinitionBuilder(IEnumerable<string>? namespaceUris = null)
        {
            if (namespaceUris != null)
            {
                m_namespaceUris.AddRange(namespaceUris);
            }
        }

        /// <summary>
        /// The namespaces the manager owns.
        /// </summary>
        public IReadOnlyList<string> NamespaceUris => m_namespaceUris;

        /// <summary>
        /// Adds a node source.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="source"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder AddNodes(NodeSource source)
        {
            ThrowIfBuilt();
            m_nodeSources.Add(source ?? throw new ArgumentNullException(nameof(source)));
            return this;
        }

        /// <summary>
        /// Adds the nodes a synchronous factory creates, such as the generated
        /// <c>NodeStateCollection.Add{Model}(context)</c>.
        /// </summary>
        public AddressSpaceDefinitionBuilder AddNodes(Func<ISystemContext, NodeStateCollection> factory)
        {
            return AddNodes(NodeSource.FromFactory(factory));
        }

        /// <summary>
        /// Adds the nodes an asynchronous factory creates.
        /// </summary>
        public AddressSpaceDefinitionBuilder AddNodes(
            Func<ISystemContext, CancellationToken, ValueTask<NodeStateCollection>> factory)
        {
            return AddNodes(NodeSource.FromAsyncFactory(factory));
        }

        /// <summary>
        /// Adds the nodes of an embedded node set resource.
        /// </summary>
        public AddressSpaceDefinitionBuilder AddNodeSetResource(
            System.Reflection.Assembly assembly,
            string resourcePath)
        {
            return AddNodes(NodeSource.FromResource(assembly, resourcePath));
        }

        /// <summary>
        /// Runs <paramref name="hook"/> for every instance of
        /// <paramref name="typeDefinitionId"/> - at activation for the predefined
        /// nodes and at runtime for nodes added later.
        /// </summary>
        /// <typeparam name="TState">The node class the hook works with.</typeparam>
        /// <param name="typeDefinitionId">The type definition to match.</param>
        /// <param name="hook">The hook.</param>
        /// <param name="create">
        /// Creates the active node when a matched node is not a <typeparamref name="TState"/>;
        /// it receives the parent. Without it such a node fails the registration.
        /// </param>
        /// <param name="includeSubtypes">Whether instances of subtypes match too.</param>
        /// <exception cref="ArgumentNullException"><paramref name="hook"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="typeDefinitionId"/> is null.</exception>
        public AddressSpaceDefinitionBuilder OnInstanceOf<TState>(
            ExpandedNodeId typeDefinitionId,
            InstanceHook<TState> hook,
            Func<NodeState?, TState>? create = null,
            bool includeSubtypes = true)
            where TState : NodeState
        {
            ThrowIfBuilt();
            if (typeDefinitionId.IsNull)
            {
                throw new ArgumentException("A type definition is required.", nameof(typeDefinitionId));
            }
            if (hook == null)
            {
                throw new ArgumentNullException(nameof(hook));
            }
            m_instanceHooks.Add(
                InstanceHookRegistration.Create(typeDefinitionId, includeSubtypes, hook, create));
            return this;
        }

        /// <summary>
        /// Synchronous form of
        /// <see cref="OnInstanceOf{TState}(ExpandedNodeId, InstanceHook{TState}, Func{NodeState, TState}, bool)"/>.
        /// </summary>
        /// <typeparam name="TState">The node class the hook expects.</typeparam>
        /// <param name="typeDefinitionId">The type definition.</param>
        /// <param name="hook">The hook.</param>
        /// <param name="create">Creates the active node when the loaded node is not a <typeparamref name="TState"/>.</param>
        /// <param name="includeSubtypes">Whether instances of subtypes match.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="hook"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder OnInstanceOf<TState>(
            ExpandedNodeId typeDefinitionId,
            Action<InstanceHookContext, TState> hook,
            Func<NodeState?, TState>? create = null,
            bool includeSubtypes = true)
            where TState : NodeState
        {
            if (hook == null)
            {
                throw new ArgumentNullException(nameof(hook));
            }
            return OnInstanceOf<TState>(
                typeDefinitionId,
                (context, node) =>
                {
                    hook(context, node);
                    return default;
                },
                create,
                includeSubtypes);
        }

        /// <summary>
        /// Runs <paramref name="hook"/> once, at activation, for the node
        /// <paramref name="nodeId"/>.
        /// </summary>
        /// <typeparam name="TState">The node class the hook expects.</typeparam>
        /// <param name="nodeId">The node.</param>
        /// <param name="hook">The hook.</param>
        /// <param name="optional">
        /// When <c>false</c> (the default) activation fails if the node does not exist.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="hook"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="nodeId"/> is null.</exception>
        public AddressSpaceDefinitionBuilder OnNode<TState>(
            ExpandedNodeId nodeId,
            InstanceHook<TState> hook,
            bool optional = false)
            where TState : NodeState
        {
            ThrowIfBuilt();
            if (nodeId.IsNull)
            {
                throw new ArgumentException("A NodeId is required.", nameof(nodeId));
            }
            if (hook == null)
            {
                throw new ArgumentNullException(nameof(hook));
            }
            m_nodeHooks.Add(NodeHookRegistration.Create(nodeId, optional, hook));
            return this;
        }

        /// <summary>
        /// Synchronous form of <see cref="OnNode{TState}(ExpandedNodeId, InstanceHook{TState}, bool)"/>.
        /// </summary>
        /// <typeparam name="TState">The node class the hook expects.</typeparam>
        /// <param name="nodeId">The node.</param>
        /// <param name="hook">The hook.</param>
        /// <param name="optional">When <c>false</c> activation fails if the node does not exist.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="hook"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder OnNode<TState>(
            ExpandedNodeId nodeId,
            Action<InstanceHookContext, TState> hook,
            bool optional = false)
            where TState : NodeState
        {
            if (hook == null)
            {
                throw new ArgumentNullException(nameof(hook));
            }
            return OnNode<TState>(
                nodeId,
                (context, node) =>
                {
                    hook(context, node);
                    return default;
                },
                optional);
        }

        /// <summary>
        /// Binds the value source of a variable.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="source"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder BindValue(
            ExpandedNodeId variableId,
            VariableValueSource source,
            bool optional = false)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }
            return OnNode<BaseVariableState>(
                variableId,
                (_, variable) => variable.ValueSource = source,
                optional);
        }

        /// <summary>
        /// Binds the handler of a method.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder BindMethod(
            ExpandedNodeId methodId,
            MethodCallHandler handler,
            bool optional = false)
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            return OnNode<MethodState>(
                methodId,
                (_, method) => method.OnCall = handler,
                optional);
        }

        /// <summary>
        /// Adds attribute middleware to a node.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="middleware"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder UseMiddleware(
            ExpandedNodeId nodeId,
            AttributeMiddleware middleware,
            bool optional = false)
        {
            if (middleware == null)
            {
                throw new ArgumentNullException(nameof(middleware));
            }
            return OnNode<NodeState>(
                nodeId,
                (_, node) => node.UseMiddleware(middleware),
                optional);
        }

        /// <summary>
        /// Adds a step that runs once the predefined nodes are indexed, in registration
        /// order, before the fluent authored nodes are registered, the node hooks run and
        /// references to other managers are published.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="step"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder Configure(AddressSpaceActivationStep step)
        {
            ThrowIfBuilt();
            m_configureSteps.Add(step ?? throw new ArgumentNullException(nameof(step)));
            return this;
        }

        /// <summary>
        /// Adds a step that runs after the manager is sealed.
        /// </summary>
        /// <remarks>
        /// When a step fails, the activation fails: the <see cref="OnDeactivating"/> steps run and
        /// the nodes are removed again. So other managers get the references a step adds to their
        /// nodes once the last step succeeded.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="step"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder OnActivated(AddressSpaceActivationStep step)
        {
            ThrowIfBuilt();
            m_activatedSteps.Add(step ?? throw new ArgumentNullException(nameof(step)));
            return this;
        }

        /// <summary>
        /// Adds a step that runs once the manager is published and the subsystems of the server
        /// are ready, in registration order.
        /// </summary>
        /// <remarks>
        /// For work that needs the running server, such as the registration of a historian or of
        /// dependent node managers. The server awaits the steps before clients can use the
        /// manager, at startup and when the manager is added or replaced at runtime. A class that
        /// implements <see cref="INodeManagerReadinessNotification"/> completes its callback
        /// first. When a step fails, a retry continues with that step. A start of the server that
        /// is cancelled waits until the running step has ended, so a step observes its token.
        /// Ordinary requests do not reach the manager before the steps have completed: a step
        /// reads its nodes, and publishes dependent node managers, with
        /// <see cref="AddressSpaceActivationContext.Readiness"/>.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="step"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder OnServerReady(AddressSpaceActivationStep step)
        {
            ThrowIfBuilt();
            m_serverReadySteps.Add(step ?? throw new ArgumentNullException(nameof(step)));
            return this;
        }

        /// <summary>
        /// Adds a step that stops what the manager runs, such as a timer or a simulation, before
        /// its nodes are released.
        /// </summary>
        /// <remarks>
        /// The steps run once, in reverse registration order, when the address space is deleted
        /// or, if that never happened, when the manager is disposed. They also run when the
        /// activation failed, so a step must accept that what it stops was never started. The
        /// nodes are released once the steps have completed, also when a step fails. Release
        /// resources the nodes still use with <see cref="OnDispose"/>.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="stop"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder OnDeactivating(Func<ValueTask> stop)
        {
            ThrowIfBuilt();
            m_deactivatingSteps.Add(stop ?? throw new ArgumentNullException(nameof(stop)));
            return this;
        }

        /// <summary>
        /// Adds an observer of the manager's monitoring and session events.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="observer"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder Observe(NodeManagerObserver observer)
        {
            ThrowIfBuilt();
            m_observers.Add(observer ?? throw new ArgumentNullException(nameof(observer)));
            return this;
        }

        /// <summary>
        /// Uses <paramref name="historian"/> for the manager's historizing nodes, instead of the
        /// server's historian registry and of overriding <c>GetHistorianProvider</c>.
        /// </summary>
        /// <remarks>
        /// The historian counts for the HistoryServerCapabilities of the server while the manager
        /// is part of it. It is not added to the historian registry. <c>Historize()</c> of the
        /// fluent builder registers and captures the variables of the manager with it.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="historian"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder UseHistorian(IHistorianProvider historian)
        {
            ThrowIfBuilt();
            m_historian = historian ?? throw new ArgumentNullException(nameof(historian));
            m_historianSelector = null;
            return this;
        }

        /// <summary>
        /// Asks <paramref name="select"/> for the historian of a historizing node each time a
        /// history service needs it.
        /// </summary>
        /// <remarks>
        /// For a historian that is created after the definition, for example once the server has
        /// started, or that differs between nodes. While the result is <c>null</c> the server's
        /// historian registry applies. The server does not count these historians for its
        /// HistoryServerCapabilities; register them with the server for that.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="select"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder UseHistorian(Func<NodeState, IHistorianProvider?> select)
        {
            ThrowIfBuilt();
            m_historianSelector = select ?? throw new ArgumentNullException(nameof(select));
            m_historian = null;
            return this;
        }

        /// <summary>
        /// Lets clients add and delete nodes and references of the manager with the
        /// NodeManagement services. The permissions of the nodes still apply.
        /// </summary>
        public AddressSpaceDefinitionBuilder AllowNodeManagement()
        {
            ThrowIfBuilt();
            m_allowsNodeManagement = true;
            return this;
        }

        /// <summary>
        /// Checks the filter of a data change monitored item when the item is created, modified
        /// or taken over from a replaced manager. The server validates the filters that are not
        /// refused.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="validator"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder ValidateMonitoringFilter(MonitoringFilterValidator validator)
        {
            ThrowIfBuilt();
            m_filterValidators.Add(validator ?? throw new ArgumentNullException(nameof(validator)));
            return this;
        }

        /// <summary>
        /// Adds a step that releases a resource of the manager when the manager is disposed.
        /// </summary>
        /// <remarks>
        /// The steps run in reverse registration order, once no service uses the manager any more
        /// and its nodes and monitored items are released. They also run when the activation
        /// failed. Stop a timer or a simulation that uses the nodes with
        /// <see cref="OnDeactivating"/>.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="release"/> is <c>null</c>.</exception>
        public AddressSpaceDefinitionBuilder OnDispose(Func<ValueTask> release)
        {
            ThrowIfBuilt();
            m_disposeSteps.Add(release ?? throw new ArgumentNullException(nameof(release)));
            return this;
        }

        /// <summary>
        /// Freezes the builder into an <see cref="AddressSpaceDefinition"/>.
        /// </summary>
        public AddressSpaceDefinition Build()
        {
            ThrowIfBuilt();
            m_built = true;
            return new AddressSpaceDefinition(
                [.. m_namespaceUris],
                [.. m_nodeSources],
                [.. m_instanceHooks],
                [.. m_nodeHooks],
                [.. m_configureSteps],
                [.. m_activatedSteps],
                [.. m_observers],
                m_historian)
            {
                AllowsNodeManagement = m_allowsNodeManagement,
                HistorianSelector = m_historianSelector ?? (m_historian is { } historian ? _ => historian : null),
                FilterValidators = [.. m_filterValidators],
                DisposeSteps = [.. m_disposeSteps],
                DeactivatingSteps = [.. m_deactivatingSteps],
                ServerReadySteps = [.. m_serverReadySteps]
            };
        }

        private void ThrowIfBuilt()
        {
            if (m_built)
            {
                throw new InvalidOperationException("The address space definition is already built.");
            }
        }

        private readonly List<string> m_namespaceUris = [];
        private readonly List<NodeSource> m_nodeSources = [];
        private readonly List<InstanceHookRegistration> m_instanceHooks = [];
        private readonly List<NodeHookRegistration> m_nodeHooks = [];
        private readonly List<AddressSpaceActivationStep> m_configureSteps = [];
        private readonly List<AddressSpaceActivationStep> m_activatedSteps = [];
        private readonly List<NodeManagerObserver> m_observers = [];
        private readonly List<MonitoringFilterValidator> m_filterValidators = [];
        private readonly List<Func<ValueTask>> m_disposeSteps = [];
        private readonly List<Func<ValueTask>> m_deactivatingSteps = [];
        private readonly List<AddressSpaceActivationStep> m_serverReadySteps = [];
        private IHistorianProvider? m_historian;
        private Func<NodeState, IHistorianProvider?>? m_historianSelector;
        private bool m_allowsNodeManagement;
        private bool m_built;
    }
}
