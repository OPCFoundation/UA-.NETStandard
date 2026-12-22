// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Runs when a node of interest is registered in a manager's address space.
    /// </summary>
    /// <typeparam name="TState">The node class the hook works with.</typeparam>
    /// <param name="context">Describes the registration.</param>
    /// <param name="node">The node, with its final NodeId and its children, not yet indexed.</param>
    public delegate ValueTask InstanceHook<in TState>(InstanceHookContext context, TState node)
        where TState : NodeState;

    /// <summary>
    /// Describes the registration an <see cref="InstanceHook{TState}"/> runs in.
    /// </summary>
    public readonly struct InstanceHookContext
    {
        /// <summary>
        /// Creates a context.
        /// </summary>
        internal InstanceHookContext(
            AsyncCustomNodeManager nodeManager,
            ISystemContext systemContext,
            bool isActivation,
            CancellationToken cancellationToken)
        {
            NodeManager = nodeManager;
            SystemContext = systemContext;
            IsActivation = isActivation;
            CancellationToken = cancellationToken;
        }

        /// <summary>
        /// The manager that registers the node.
        /// </summary>
        public AsyncCustomNodeManager NodeManager { get; }

        /// <summary>
        /// The system context of the registration.
        /// </summary>
        public ISystemContext SystemContext { get; }

        /// <summary>
        /// <c>true</c> while the manager activates its <see cref="AddressSpaceDefinition"/>;
        /// <c>false</c> for a node added at runtime through the
        /// <see cref="IAddressSpaceEditor"/> or the AddNodes service.
        /// </summary>
        public bool IsActivation { get; }

        /// <summary>
        /// Cancels the registration.
        /// </summary>
        public CancellationToken CancellationToken { get; }

        /// <summary>
        /// The typed callback context for value sources and method handlers wired by
        /// the hook.
        /// </summary>
        public NodeCallbackContext CallbackContext => new(SystemContext, CancellationToken);
    }

    /// <summary>
    /// An instance hook registered on an <see cref="AddressSpaceDefinition"/>: runs for
    /// every instance of a type definition (and, optionally, its subtypes).
    /// </summary>
    public sealed class InstanceHookRegistration
    {
        internal InstanceHookRegistration(
            ExpandedNodeId typeDefinitionId,
            bool includeSubtypes,
            Type stateType,
            Func<InstanceHookContext, NodeState, ValueTask<NodeState>> invoke)
        {
            TypeDefinitionId = typeDefinitionId;
            IncludeSubtypes = includeSubtypes;
            StateType = stateType;
            Invoke = invoke;
        }

        /// <summary>
        /// The type definition the hook matches.
        /// </summary>
        public ExpandedNodeId TypeDefinitionId { get; }

        /// <summary>
        /// Whether instances of subtypes match as well.
        /// </summary>
        public bool IncludeSubtypes { get; }

        /// <summary>
        /// The node class the hook works with.
        /// </summary>
        public Type StateType { get; }

        /// <summary>
        /// Runs the hook, upgrading the node first when needed, and returns the node to
        /// register (the replacement after an upgrade).
        /// </summary>
        internal Func<InstanceHookContext, NodeState, ValueTask<NodeState>> Invoke { get; }

        internal static InstanceHookRegistration Create<TState>(
            ExpandedNodeId typeDefinitionId,
            bool includeSubtypes,
            InstanceHook<TState> hook,
            Func<NodeState?, TState>? create)
            where TState : NodeState
        {
            return new InstanceHookRegistration(
                typeDefinitionId,
                includeSubtypes,
                typeof(TState),
                (context, node) => InvokeTyped(context, node, hook, create, typeDefinitionId));
        }

        private static ValueTask<NodeState> InvokeTyped<TState>(
            InstanceHookContext context,
            NodeState node,
            InstanceHook<TState> hook,
            Func<NodeState?, TState>? create,
            ExpandedNodeId typeDefinitionId)
            where TState : NodeState
        {
            if (node is not TState typed)
            {
                if (create == null)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadConfigurationError,
                        "Instance hook for type '{0}' expects a {1} but node '{2}' is a {3}; " +
                        "pass a create factory to upgrade it.",
                        typeDefinitionId,
                        typeof(TState).Name,
                        node.NodeId,
                        node.GetType().Name);
                }
                typed = Upgrade(context, node, create);
            }

            ValueTask pending = hook(context, typed);
            if (pending.IsCompletedSuccessfully)
            {
                // a pooled source is released only once its result is read.
                pending.GetAwaiter().GetResult();
                return new ValueTask<NodeState>(typed);
            }
            return AwaitAsync(pending, typed);

            static async ValueTask<NodeState> AwaitAsync(ValueTask pending, NodeState result)
            {
                await pending.ConfigureAwait(false);
                return result;
            }
        }

        /// <summary>
        /// Replaces a passive node with the active class the hook expects: the active
        /// node copies the passive one (attributes and children) and takes its place
        /// under the parent.
        /// </summary>
        /// <typeparam name="TState">The active node class.</typeparam>
        private static TState Upgrade<TState>(
            InstanceHookContext context,
            NodeState passive,
            Func<NodeState?, TState> create)
            where TState : NodeState
        {
            NodeState? parent = (passive as BaseInstanceState)?.Parent;
            TState active = create(parent) ??
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The create factory of an instance hook returned null for node '{0}'.",
                    passive.NodeId);
            context.CancellationToken.ThrowIfCancellationRequested();
            active.Create(context.SystemContext, passive);
            if (parent != null && active is BaseInstanceState activeInstance)
            {
                parent.ReplaceChild(context.SystemContext, activeInstance);
            }
            return active;
        }
    }

    /// <summary>
    /// A hook registered on an <see cref="AddressSpaceDefinition"/> for one node.
    /// </summary>
    public sealed class NodeHookRegistration
    {
        internal NodeHookRegistration(
            ExpandedNodeId nodeId,
            bool optional,
            Type stateType,
            Func<InstanceHookContext, NodeState, ValueTask> invoke)
        {
            NodeId = nodeId;
            Optional = optional;
            StateType = stateType;
            Invoke = invoke;
        }

        /// <summary>
        /// The node the hook runs for.
        /// </summary>
        public ExpandedNodeId NodeId { get; }

        /// <summary>
        /// When <c>false</c> (the default) activation fails if the node does not exist.
        /// </summary>
        public bool Optional { get; }

        /// <summary>
        /// The node class the hook expects.
        /// </summary>
        public Type StateType { get; }

        internal Func<InstanceHookContext, NodeState, ValueTask> Invoke { get; }

        internal static NodeHookRegistration Create<TState>(
            ExpandedNodeId nodeId,
            bool optional,
            InstanceHook<TState> hook)
            where TState : NodeState
        {
            return new NodeHookRegistration(
                nodeId,
                optional,
                typeof(TState),
                (context, node) =>
                {
                    if (node is not TState typed)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadConfigurationError,
                            "Node hook for '{0}' expects a {1} but the node is a {2}.",
                            nodeId,
                            typeof(TState).Name,
                            node.GetType().Name);
                    }
                    return hook(context, typed);
                });
        }
    }
}
