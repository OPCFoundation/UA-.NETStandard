// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Fluent
{
    /// <summary>
    /// Determines whether a virtual-node family recognizes a
    /// <see cref="NodeId"/>.
    /// </summary>
    public delegate bool VirtualNodeIdPredicate(NodeId nodeId);

    /// <summary>
    /// Materializes a virtual node for one service operation.
    /// </summary>
    public delegate ValueTask<NodeState?> VirtualNodeResolver(
        ISystemContext context,
        NodeId nodeId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Configures callbacks shared by a family of nodes that are
    /// materialized on demand.
    /// </summary>
    public interface IVirtualNodeBuilder
    {
        /// <summary>
        /// Reads the value of the materialized variables through
        /// <paramref name="handler"/>.
        /// </summary>
        IVirtualNodeBuilder OnRead(ValueReadHandler handler);

        /// <summary>
        /// Reads the value of the materialized variables through the
        /// asynchronous <paramref name="handler"/>.
        /// </summary>
        IVirtualNodeBuilder OnRead(ValueReadCallback handler);

        /// <summary>
        /// Passes values written to the materialized variables to
        /// <paramref name="handler"/>.
        /// </summary>
        IVirtualNodeBuilder OnWrite(ValueWriteHandler handler);

        /// <summary>
        /// Passes values written to the materialized variables to the
        /// asynchronous <paramref name="handler"/>.
        /// </summary>
        IVirtualNodeBuilder OnWrite(ValueWriteCallback handler);

        /// <summary>
        /// Assigns the value source of the materialized variables.
        /// </summary>
        IVirtualNodeBuilder WithValueSource(VariableValueSource source);

        /// <summary>
        /// Assigns <see cref="MethodState.OnCall"/> of the materialized methods.
        /// </summary>
        IVirtualNodeBuilder OnCall(MethodCallHandler handler);

        /// <summary>
        /// Assigns <see cref="MethodState.OnCall"/> of the materialized methods from a
        /// handler that completes synchronously (see <see cref="MethodCall.FromSync"/>).
        /// </summary>
        IVirtualNodeBuilder OnCall(Func<NodeCallbackContext, MethodCall, ServiceResult> handler);

        /// <summary>
        /// Routes history reads for the virtual family.
        /// </summary>
        IVirtualNodeBuilder OnHistoryRead(HistoryReadHandler handler);

        /// <summary>
        /// Routes history updates for the virtual family.
        /// </summary>
        IVirtualNodeBuilder OnHistoryUpdate(HistoryUpdateHandler handler);

        /// <summary>
        /// Wires <see cref="NodeState.OnConditionRefresh"/>.
        /// </summary>
        IVirtualNodeBuilder OnConditionRefresh(ConditionRefreshHandler handler);

        /// <summary>
        /// Invoked after a monitored item is created for a virtual node.
        /// </summary>
        IVirtualNodeBuilder OnMonitoredItemCreated(MonitoredItemCreatedHandler handler);

        /// <summary>
        /// Participates in monitored-item creation for the virtual family.
        /// </summary>
        IVirtualNodeBuilder OnCreateMonitoredItem(MonitoredItemCreatingHandler handler);

        /// <summary>
        /// Invoked after a monitored item has been modified successfully.
        /// </summary>
        IVirtualNodeBuilder OnMonitoredItemModified(MonitoredItemModifiedHandler handler);

        /// <summary>
        /// Invoked after a monitored item has been deleted successfully.
        /// </summary>
        IVirtualNodeBuilder OnMonitoredItemDeleted(MonitoredItemDeletedHandler handler);

        /// <summary>
        /// Invoked after a monitored item's monitoring mode changes.
        /// </summary>
        IVirtualNodeBuilder OnMonitoringModeChanged(MonitoringModeChangedHandler handler);

        /// <summary>
        /// Wires <see cref="NodeState.OnReportEvent"/>.
        /// </summary>
        IVirtualNodeBuilder OnEvent(EventNotificationHandler handler);

        /// <summary>
        /// Wires <see cref="NodeState.OnCreateBrowser"/>.
        /// </summary>
        IVirtualNodeBuilder OnCreateBrowser(NodeStateCreateBrowserEventHandler handler);
    }

    /// <summary>
    /// Registers virtual-node families on a fluent node manager.
    /// </summary>
    public static class VirtualNodeBuilderExtensions
    {
        /// <summary>
        /// Registers a family of nodes recognized cheaply by
        /// <paramref name="predicate"/> and materialized asynchronously by
        /// <paramref name="resolver"/>.
        /// </summary>
        /// <param name="builder">The fluent node-manager builder.</param>
        /// <param name="predicate">The inexpensive virtual-family ownership test.</param>
        /// <param name="resolver">The asynchronous resolver for a recognized node identifier.</param>
        /// <exception cref="ArgumentNullException">The predicate or resolver is null.</exception>
        public static IVirtualNodeBuilder ResolveNodes(
            this INodeManagerBuilder builder,
            VirtualNodeIdPredicate predicate,
            VirtualNodeResolver resolver)
        {
            if (predicate == null)
            {
                throw new ArgumentNullException(nameof(predicate));
            }
            if (resolver == null)
            {
                throw new ArgumentNullException(nameof(resolver));
            }

            NodeManagerBuilder concrete =
                FluentNodeManagerBase.ResolveAttachedBuilder(builder, "ResolveNodes");
            return concrete.RegisterVirtualNodes(predicate, resolver);
        }
    }

    /// <summary>
    /// Stores the callback template applied to each materialized member of a virtual-node family.
    /// </summary>
    internal sealed class VirtualNodeRegistration : IVirtualNodeBuilder
    {
        public VirtualNodeRegistration(
            NodeManagerBuilder owner,
            VirtualNodeIdPredicate predicate,
            VirtualNodeResolver resolver)
        {
            Owner = owner;
            Predicate = predicate;
            Resolver = resolver;
        }

        public NodeManagerBuilder Owner { get; }

        public VirtualNodeIdPredicate Predicate { get; }

        public VirtualNodeResolver Resolver { get; }

        public HistoryReadHandler? HistoryRead { get; private set; }

        public HistoryUpdateHandler? HistoryUpdate { get; private set; }

        public MonitoredItemCreatedHandler? MonitoredItemCreated { get; private set; }

        public MonitoredItemCreatingHandler? MonitoredItemCreating { get; private set; }

        public MonitoredItemModifiedHandler? MonitoredItemModified { get; private set; }

        public MonitoredItemDeletedHandler? MonitoredItemDeleted { get; private set; }

        public MonitoringModeChangedHandler? MonitoringModeChanged { get; private set; }

        public IVirtualNodeBuilder OnRead(ValueReadHandler handler)
        {
            return OnRead(FluentValueSlots.ToCallback(handler));
        }

        public IVirtualNodeBuilder OnRead(ValueReadCallback handler)
        {
            ThrowIfValueSourceRegistered("OnRead");
            m_read = SetOnce(m_read, handler, "OnRead");
            return this;
        }

        public IVirtualNodeBuilder OnWrite(ValueWriteHandler handler)
        {
            return OnWrite(FluentValueSlots.ToCallback(handler));
        }

        public IVirtualNodeBuilder OnWrite(ValueWriteCallback handler)
        {
            ThrowIfValueSourceRegistered("OnWrite");
            m_write = SetOnce(m_write, handler, "OnWrite");
            return this;
        }

        public IVirtualNodeBuilder WithValueSource(VariableValueSource source)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }
            if (m_read != null || m_write != null || m_valueSource != null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The virtual-node family already has a value source registered.");
            }
            m_valueSource = source;
            return this;
        }

        public IVirtualNodeBuilder OnCall(MethodCallHandler handler)
        {
            Owner.ThrowIfSealed();
            m_call = SetOnce(m_call, handler, "OnCall");
            return this;
        }

        public IVirtualNodeBuilder OnCall(Func<NodeCallbackContext, MethodCall, ServiceResult> handler)
        {
            return OnCall(MethodCall.FromSync(handler));
        }

        private void ThrowIfValueSourceRegistered(string name)
        {
            if (m_valueSource != null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The virtual-node family already has a value source; {0} cannot be added.",
                    name);
            }
        }

        public IVirtualNodeBuilder OnHistoryRead(HistoryReadHandler handler)
        {
            HistoryRead = SetOnce(HistoryRead, handler, "OnHistoryRead");
            return this;
        }

        public IVirtualNodeBuilder OnHistoryUpdate(HistoryUpdateHandler handler)
        {
            HistoryUpdate = SetOnce(HistoryUpdate, handler, "OnHistoryUpdate");
            return this;
        }

        public IVirtualNodeBuilder OnConditionRefresh(ConditionRefreshHandler handler)
        {
            m_conditionRefresh = SetOnce(
                m_conditionRefresh,
                handler,
                "OnConditionRefresh");
            return this;
        }

        public IVirtualNodeBuilder OnMonitoredItemCreated(
            MonitoredItemCreatedHandler handler)
        {
            MonitoredItemCreated = SetOnce(
                MonitoredItemCreated,
                handler,
                "OnMonitoredItemCreated");
            return this;
        }

        public IVirtualNodeBuilder OnCreateMonitoredItem(
            MonitoredItemCreatingHandler handler)
        {
            MonitoredItemCreating = SetOnce(
                MonitoredItemCreating,
                handler,
                "OnCreateMonitoredItem");
            return this;
        }

        public IVirtualNodeBuilder OnMonitoredItemModified(
            MonitoredItemModifiedHandler handler)
        {
            MonitoredItemModified = SetOnce(
                MonitoredItemModified,
                handler,
                "OnMonitoredItemModified");
            return this;
        }

        public IVirtualNodeBuilder OnMonitoredItemDeleted(
            MonitoredItemDeletedHandler handler)
        {
            MonitoredItemDeleted = SetOnce(
                MonitoredItemDeleted,
                handler,
                "OnMonitoredItemDeleted");
            return this;
        }

        public IVirtualNodeBuilder OnMonitoringModeChanged(
            MonitoringModeChangedHandler handler)
        {
            MonitoringModeChanged = SetOnce(
                MonitoringModeChanged,
                handler,
                "OnMonitoringModeChanged");
            return this;
        }

        public IVirtualNodeBuilder OnEvent(EventNotificationHandler handler)
        {
            m_event = SetOnce(m_event, handler, "OnEvent");
            return this;
        }

        public IVirtualNodeBuilder OnCreateBrowser(
            NodeStateCreateBrowserEventHandler handler)
        {
            m_createBrowser = SetOnce(
                m_createBrowser,
                handler,
                "OnCreateBrowser");
            return this;
        }

        /// <summary>
        /// Applies the family's handlers to a materialized node without replacing occupied slots.
        /// </summary>
        /// <param name="node">The materialized node.</param>
        /// <exception cref="ServiceResultException">
        /// A callback slot is occupied or the materialized node has the wrong node class.
        /// </exception>
        public void Apply(NodeState node)
        {
            lock (m_applyLock)
            {
                if (m_applied.TryGetValue(node, out _))
                {
                    return;
                }

                if (HasVariableHandlers())
                {
                    if (node is not BaseVariableState)
                    {
                        throw CreateTypeMismatch(node, "variable");
                    }

                    if (m_valueSource != null)
                    {
                        FluentValueSlots.SetSource(node, m_valueSource);
                    }
                    else
                    {
                        FluentValueSlots.AddCallback(node, m_read, m_write);
                    }
                }

                if (m_call != null)
                {
                    if (node is not MethodState)
                    {
                        throw CreateTypeMismatch(node, "method");
                    }

                    FluentValueSlots.SetCall(node, m_call);
                }

                if (m_conditionRefresh != null)
                {
                    if (node.OnConditionRefresh != null)
                    {
                        throw CreateOccupiedSlot(node, "OnConditionRefresh");
                    }
                    node.OnConditionRefresh = (context, source, events) =>
                        m_conditionRefresh(context, source, events);
                }

                if (m_event != null)
                {
                    if (node.OnReportEvent != null)
                    {
                        throw CreateOccupiedSlot(node, "OnEvent");
                    }
                    node.OnReportEvent = (context, source, @event) =>
                        m_event(context, source, @event);
                }

                if (m_createBrowser != null)
                {
                    if (node.OnCreateBrowser != null)
                    {
                        throw CreateOccupiedSlot(node, "OnCreateBrowser");
                    }
                    node.OnCreateBrowser = m_createBrowser;
                }

                m_applied.Add(node, AppliedMarker.Instance);
            }
        }
        private bool HasVariableHandlers()
        {
            return m_read != null || m_write != null || m_valueSource != null;
        }

        private static T SetOnce<T>(T? current, T handler, string name)
            where T : Delegate
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            if (current != null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The virtual-node family already has a {0} handler registered.",
                    name);
            }
            return handler;
        }

        private static void SetSlot<T>(
            ref T? slot,
            T? handler,
            NodeState node,
            string name)
            where T : Delegate
        {
            if (handler == null)
            {
                return;
            }
            if (slot != null)
            {
                throw CreateOccupiedSlot(node, name);
            }
            slot = handler;
        }

        private static ServiceResultException CreateOccupiedSlot(
            NodeState node,
            string name)
        {
            return ServiceResultException.Create(
                StatusCodes.BadConfigurationError,
                "Virtual node '{0}' (id '{1}') already has a {2} handler.",
                node.BrowseName,
                node.NodeId,
                name);
        }

        private static ServiceResultException CreateTypeMismatch(
            NodeState node,
            string expected)
        {
            return ServiceResultException.Create(
                StatusCodes.BadTypeMismatch,
                "Virtual node '{0}' (id '{1}') is not a {2} node.",
                node.BrowseName,
                node.NodeId,
                expected);
        }

        private sealed class AppliedMarker
        {
            public static readonly AppliedMarker Instance = new();
        }

        private readonly ConditionalWeakTable<NodeState, AppliedMarker> m_applied = new();
        private readonly Lock m_applyLock = new();
        private ValueReadCallback? m_read;
        private ValueWriteCallback? m_write;
        private VariableValueSource? m_valueSource;
        private MethodCallHandler? m_call;

        private ConditionRefreshHandler? m_conditionRefresh;
        private EventNotificationHandler? m_event;
        private NodeStateCreateBrowserEventHandler? m_createBrowser;
    }
}
