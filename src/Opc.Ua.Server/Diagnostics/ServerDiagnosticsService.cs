// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The server, session and subscription diagnostics of OPC UA Part 5 §6.3.3-§6.3.6, hosted
    /// by the <see cref="ServerNodeManager"/> that owns their nodes: the ServerDiagnosticsSummary,
    /// the SessionsDiagnosticsSummary, the session, session security and subscription diagnostics
    /// arrays and objects, the periodic diagnostics scan and the sampling of the namespace 0
    /// variables that need it. The service owns no nodes; it creates and deletes them through the
    /// server node manager (<see cref="IServerNodeManagerHost"/>).
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1001:Types that own disposable fields should be disposable",
        Justification = "The hosting ServerNodeManager owns the lifetime: it stops the timers on Dispose and " +
            "disposes the transition semaphore through ExitFinalTransition when it is disposed asynchronously.")]
    public sealed class ServerDiagnosticsService : IServerDiagnostics
    {
        /// <summary>
        /// Creates the diagnostics of the server whose diagnostics nodes are owned by
        /// <paramref name="host"/>.
        /// </summary>
        /// <param name="host">The server node manager.</param>
        /// <param name="timeProvider">
        /// The <see cref="TimeProvider"/> used by the diagnostics-scan and sampling timers and
        /// for the scan-throttle wall-clock checks.
        /// </param>
        /// <param name="logger">The logger.</param>
        internal ServerDiagnosticsService(
            IServerNodeManagerHost host,
            TimeProvider timeProvider,
            ILogger logger)
        {
            m_host = host;
            m_timeProvider = timeProvider;
            m_logger = logger;
            m_sessions = [];
            m_subscriptions = [];
            DiagnosticsEnabled = true;
            m_doScanBusy = false;
            m_sampledItems = [];
            m_minimumSamplingInterval = 100;
        }

        /// <summary>
        /// Stops the diagnostics scan and the sampling for good when the host is disposed.
        /// </summary>
        internal void Dispose()
        {
            lock (m_diagnosticsLock)
            {
                m_diagnosticsDisposed = true;
                m_diagnosticsScanTimer?.Dispose();
                m_diagnosticsScanTimer = null;
                m_samplingTimer?.Dispose();
                m_samplingTimer = null;
                m_sampledItems.Clear();
            }
        }

        /// <summary>
        /// Stops the sampling when the host is disposed asynchronously.
        /// </summary>
        internal void StopSampling()
        {
            lock (m_diagnosticsLock)
            {
                m_samplingTimer?.Dispose();
                m_samplingTimer = null;
                m_sampledItems.Clear();
            }
        }

        /// <summary>
        /// Waits for a running enable or disable transition before the host tears down; the
        /// host calls <see cref="ExitFinalTransition"/> when it is done.
        /// </summary>
        internal Task EnterFinalTransitionAsync()
        {
            return m_diagnosticsTransitionSemaphore.WaitAsync();
        }

        /// <summary>
        /// Ends the teardown started by <see cref="EnterFinalTransitionAsync"/>; no transition
        /// can start afterwards.
        /// </summary>
        internal void ExitFinalTransition()
        {
            m_diagnosticsTransitionSemaphore.Release();
            m_diagnosticsTransitionSemaphore.Dispose();
        }

        /// <summary>
        /// Returns true of the node is a diagnostics node.
        /// </summary>
        private static bool IsDiagnosticsNode(NodeState node)
        {
            if (node == null)
            {
                return false;
            }

            if (!IsDiagnosticsStructureNode(node))
            {
                if (node is not BaseInstanceState instance)
                {
                    return false;
                }

                return IsDiagnosticsStructureNode(instance.Parent!);
            }

            return true;
        }

        /// <summary>
        /// Returns true of the node is a diagnostics node.
        /// </summary>
        private static bool IsDiagnosticsStructureNode(NodeState node)
        {
            if (node is not BaseInstanceState instance)
            {
                return false;
            }

            NodeId typeId = instance.TypeDefinitionId;

            if (typeId.IsNull ||
                typeId.NamespaceIndex != 0 ||
                !typeId.TryGetValue(out uint numericId))
            {
                return false;
            }

            switch (numericId)
            {
                case VariableTypes.ServerDiagnosticsSummaryType:
                case ObjectTypes.SessionDiagnosticsObjectType:
                case VariableTypes.SessionDiagnosticsVariableType:
                case VariableTypes.SessionDiagnosticsArrayType:
                case VariableTypes.SessionSecurityDiagnosticsType:
                case VariableTypes.SessionSecurityDiagnosticsArrayType:
                case VariableTypes.SubscriptionDiagnosticsType:
                case VariableTypes.SubscriptionDiagnosticsArrayType:
                case VariableTypes.SamplingIntervalDiagnosticsArrayType:
                    return true;
                default:
                    return false;
            }
        }

        /// <inheritdoc/>
        public void ForceDiagnosticsScan()
        {
            m_forceDiagnosticsScan = true;
        }

        /// <inheritdoc/>
        public bool DiagnosticsEnabled { get; private set; }

        /// <inheritdoc/>
        /// <remarks>
        /// Implements the ServerDiagnostics.EnabledFlag semantics of OPC UA Part 5 §6.3.3.
        /// Disabling stops the collection: the static diagnostic Variables return
        /// Bad_NotReadable and the dynamic Session and Subscription diagnostic Nodes are
        /// removed from the AddressSpace. The Server keeps track of the live Sessions and
        /// Subscriptions, so enabling the collection again restores their diagnostic Nodes
        /// with the same NodeIds. Sessions and Subscriptions created while the collection is
        /// disabled get their NodeIds assigned and their diagnostic Nodes are added when the
        /// collection is enabled. The server-wide counters are cumulative and are not reset
        /// by either transition.
        /// </remarks>
        public async ValueTask SetDiagnosticsEnabledAsync(
            ServerSystemContext context,
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            using ServerNodeManager.HostOperation nodeOperation = m_host.BeginOperation();

            // Transitions are serialized for their whole duration, including the removal of the
            // dynamic nodes, so that an enable cannot restore nodes that a still running disable
            // deletes afterwards. Once started, a transition is not cancelled half way.
            await m_diagnosticsTransitionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await SetDiagnosticsEnabledCoreAsync(context, enabled).ConfigureAwait(false);
            }
            finally
            {
                m_diagnosticsTransitionSemaphore.Release();
            }
        }

        private async ValueTask SetDiagnosticsEnabledCoreAsync(ServerSystemContext context, bool enabled)
        {
            var nodesToDelete = new List<NodeState>();

            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(CancellationToken.None)
                .ConfigureAwait(false);
            try
            {
                if (enabled == DiagnosticsEnabled)
                {
                    return;
                }

                ServerDiagnosticsState diagnosticsNode = m_host.FindPredefinedNode<ServerDiagnosticsState>(
                    ObjectIds.Server_ServerDiagnostics);

                SessionDiagnosticsData[] sessions;
                SubscriptionDiagnosticsData[] subscriptions;
                lock (m_diagnosticsCollectionLock)
                {
                    sessions = [.. m_sessions];
                    subscriptions = [.. m_subscriptions];
                }

                if (!enabled)
                {
                    // stop scans; a scan that is already running holds the diagnostics lock, so
                    // the flag and the Bad_NotReadable states below are applied after it.
                    lock (m_diagnosticsLock)
                    {
                        DiagnosticsEnabled = false;
                        UpdateDiagnosticsScanTimer();

                        if (m_serverDiagnostics != null)
                        {
                            m_serverDiagnostics.Value = null!;
                            m_serverDiagnostics.Error = StatusCodes.BadNotReadable;
                            m_serverDiagnostics.Timestamp = DateTime.UtcNow;
                            m_serverDiagnostics.ChangesComplete(m_host.SystemContext);
                        }

                        SetDiagnosticsArrayStatus(diagnosticsNode, StatusCodes.BadNotReadable);
                    }

                    // remove the dynamic nodes but keep the registrations so that the
                    // nodes can be restored when the collection is enabled again.
                    SessionsDiagnosticsSummaryState? sessionsSummary = m_host.FindPredefinedNode<SessionsDiagnosticsSummaryState>(
                        ObjectIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary);
                    for (int ii = 0; ii < sessions.Length; ii++)
                    {
                        SessionDiagnosticsObjectState sessionNode = sessions[ii].Summary;
                        sessionsSummary?.RemoveReference(ReferenceTypeIds.HasComponent, false, sessionNode.NodeId);
                        nodesToDelete.Add(sessionNode);
                    }

                    SubscriptionDiagnosticsArrayState? subscriptionArray = diagnosticsNode?.SubscriptionDiagnosticsArray;
                    for (int ii = 0; ii < subscriptions.Length; ii++)
                    {
                        SubscriptionDiagnosticsState subscriptionNode = subscriptions[ii].Value.Variable;
                        subscriptionArray?.RemoveReference(ReferenceTypeIds.HasComponent, false, subscriptionNode.NodeId);
                        nodesToDelete.Add(subscriptionNode);
                    }
                }
                else
                {
                    // restore the dynamic nodes of the sessions and subscriptions that are
                    // still alive before scans resume. Sessions first, the subscriptions link to them.
                    for (int ii = 0; ii < sessions.Length; ii++)
                    {
                        SessionDiagnosticsData session = await RestoreSessionDiagnosticsAsync(
                            sessions[ii],
                            CancellationToken.None).ConfigureAwait(false);
                        lock (m_diagnosticsCollectionLock)
                        {
                            m_sessions[ii] = session;
                        }
                    }

                    for (int ii = 0; ii < subscriptions.Length; ii++)
                    {
                        SubscriptionDiagnosticsData subscription = await RestoreSubscriptionDiagnosticsAsync(
                            subscriptions[ii],
                            CancellationToken.None).ConfigureAwait(false);
                        lock (m_diagnosticsCollectionLock)
                        {
                            m_subscriptions[ii] = subscription;
                        }
                    }

                    lock (m_diagnosticsLock)
                    {
                        DiagnosticsEnabled = true;

                        // reset all diagnostics nodes.
                        if (m_serverDiagnostics != null)
                        {
                            m_serverDiagnostics.Value = null!;
                            m_serverDiagnostics.Error = StatusCodes.BadWaitingForInitialData;
                            m_serverDiagnostics.Timestamp = DateTime.UtcNow;
                        }

                        SetDiagnosticsArrayStatus(diagnosticsNode, StatusCodes.Good);
                        DoScan(true);
                        UpdateDiagnosticsScanTimer();
                    }
                }
            }
            finally
            {
                m_host.ExitAddressSpace();
            }

            // deleted outside the address space lock like DeleteSessionDiagnosticsAsync does,
            // but still inside the transition.
            for (int ii = 0; ii < nodesToDelete.Count; ii++)
            {
                await m_host.DeleteNodeAsync(context, nodesToDelete[ii].NodeId, CancellationToken.None).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Sets the status of the static diagnostic arrays and clears their values.
        /// </summary>
        /// <remarks>
        /// The session and subscription arrays are refreshed by the next scan. The
        /// SamplingIntervalDiagnosticsArray is not collected, so it reports an empty array.
        /// </remarks>
        private void SetDiagnosticsArrayStatus(ServerDiagnosticsState? diagnosticsNode, StatusCode statusCode)
        {
            if (diagnosticsNode == null)
            {
                return;
            }

            bool good = StatusCode.IsGood(statusCode);
            DateTimeUtc now = DateTimeUtc.Now;

            if (diagnosticsNode.SamplingIntervalDiagnosticsArray is { } samplingIntervals)
            {
                samplingIntervals.Value = good ? [] : default;
                samplingIntervals.StatusCode = statusCode;
                samplingIntervals.Timestamp = now;
                samplingIntervals.ClearChangeMasks(m_host.SystemContext, false);
            }

            if (diagnosticsNode.SubscriptionDiagnosticsArray is { } subscriptions)
            {
                subscriptions.Value = good ? [] : default;
                subscriptions.StatusCode = statusCode;
                subscriptions.Timestamp = now;
                subscriptions.ClearChangeMasks(m_host.SystemContext, false);
            }

            if (diagnosticsNode.SessionsDiagnosticsSummary?.SessionDiagnosticsArray is { } sessions)
            {
                sessions.Value = good ? [] : default;
                sessions.StatusCode = statusCode;
                sessions.Timestamp = now;
                sessions.ClearChangeMasks(m_host.SystemContext, false);
            }

            if (diagnosticsNode.SessionsDiagnosticsSummary?.SessionSecurityDiagnosticsArray is { } sessionSecurity)
            {
                sessionSecurity.Value = good ? [] : default;
                sessionSecurity.StatusCode = statusCode;
                sessionSecurity.Timestamp = now;
                sessionSecurity.ClearChangeMasks(m_host.SystemContext, false);
            }
        }

        /// <inheritdoc/>
        public async ValueTask CreateServerDiagnosticsAsync(
            ServerSystemContext systemContext,
            ServerDiagnosticsSummaryDataType diagnostics,
            DiagnosticsUpdateHandler updateCallback,
            CancellationToken cancellationToken)
        {
            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                // get the node.
                ServerDiagnosticsSummaryState diagnosticsNode = m_host.FindPredefinedNode<ServerDiagnosticsSummaryState>(
                    VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary);

                // wrap diagnostics in a thread safe object.
                var diagnosticsValue = new ServerDiagnosticsSummaryValue(
                    diagnosticsNode,
                    diagnostics,
                    m_diagnosticsLock)
                {
                    // must ensure the first update gets sent.
                    Value = null!,
                    Error = StatusCodes.BadWaitingForInitialData,
                    CopyPolicy = VariableCopyPolicy.Never,
                    OnBeforeRead = OnBeforeReadDiagnostics
                };
                // Hook the OnReadUserRolePermissions callback to control which user roles can access the services on this node
                diagnosticsNode.OnReadUserRolePermissions = OnReadUserRolePermissions;

                m_serverDiagnostics = diagnosticsValue;
                m_serverDiagnosticsCallback = updateCallback;

                // set up handler for session diagnostics array.
                SessionDiagnosticsArrayState array1 = m_host.FindPredefinedNode<SessionDiagnosticsArrayState>(
                    VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray);

                if (array1 != null)
                {
                    array1.ValueSource = ReadThrough(OnReadDiagnosticsArray);
                    // Hook the OnReadUserRolePermissions callback to control which user roles can access the services on this node
                    array1.OnReadUserRolePermissions = OnReadUserRolePermissions;
                }

                // set up handler for session security diagnostics array.
                SessionSecurityDiagnosticsArrayState array2 = m_host.FindPredefinedNode<SessionSecurityDiagnosticsArrayState>(
                    VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionSecurityDiagnosticsArray);

                if (array2 != null)
                {
                    array2.ValueSource = ReadThrough(OnReadDiagnosticsArray);
                    // Hook the OnReadUserRolePermissions callback to control which user roles can access the services on this node
                    array2.OnReadUserRolePermissions = OnReadUserRolePermissions;
                }

                // set up handler for subscription security diagnostics array.
                SubscriptionDiagnosticsArrayState array3 = m_host.FindPredefinedNode<SubscriptionDiagnosticsArrayState>(
                    VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray);

                if (array3 != null)
                {
                    array3.ValueSource = ReadThrough(OnReadDiagnosticsArray);
                    // Hook the OnReadUserRolePermissions callback to control which user roles can access the services on this node
                    array3.OnReadUserRolePermissions = OnReadUserRolePermissions;
                }

                // send initial update.
                DoScan(true);
            }
            finally
            {
                m_host.ExitAddressSpace();
            }
        }

        /// <inheritdoc/>
        public async ValueTask<NodeId> CreateSessionDiagnosticsAsync(
            ServerSystemContext systemContext,
            SessionDiagnosticsDataType diagnostics,
            DiagnosticsUpdateHandler updateCallback,
            SessionSecurityDiagnosticsDataType securityDiagnostics,
            DiagnosticsUpdateHandler updateSecurityCallback,
            CancellationToken cancellationToken = default)
        {
            NodeId nodeId = default;

            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(cancellationToken)
                .ConfigureAwait(false);
            SessionDiagnosticsObjectState? tempSessionNode = null;
            try
            {
                tempSessionNode = new SessionDiagnosticsObjectState(null);
                SessionDiagnosticsObjectState sessionNode = tempSessionNode;
                var browseName = QualifiedName.From(diagnostics.SessionName!);

                // A session manager may request the SessionId, for example to keep the id
                // of a session restored from another replica of a redundant server set.
                // The children still get ids from the factory; an id that is already in
                // use (or not in this manager's namespace) is replaced by a new one.
                ServerSystemContext createContext = m_host.SystemContext;
                NodeId requestedId = diagnostics.SessionId;
                if (!requestedId.IsNull &&
                    requestedId.NamespaceIndex == m_host.DiagnosticsNamespaceIndex &&
                    !IsSessionIdInUse(requestedId))
                {
                    createContext = m_host.SystemContext.Copy();
                    createContext.NodeIdFactory = new RequestedRootNodeIdFactory(
                        m_host.SystemContext.NodeIdFactory,
                        sessionNode,
                        requestedId);
                }

                if (DiagnosticsEnabled)
                {
                    // create a new instance and assign ids.
                    nodeId = await m_host.CreateNodeAsync(
                        createContext,
                        default,
                        ReferenceTypeIds.HasComponent,
                        browseName,
                        sessionNode,
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // the session nodes are not part of the address space while the
                    // collection is disabled; assign the ids so that the node can be
                    // added when the collection is enabled.
                    sessionNode.ReferenceTypeId = ReferenceTypeIds.HasComponent;
                    sessionNode.Create(createContext, default, browseName, default, true);
                    createContext.AssignInstanceNodeId(sessionNode);
                    nodeId = sessionNode.NodeId;
                }
                tempSessionNode = null; // ownership transferred to the session registration

                diagnostics.SessionId = nodeId;
                securityDiagnostics.SessionId = nodeId;

                SessionDiagnosticsData sessionData = CreateSessionDiagnosticsData(
                    sessionNode,
                    diagnostics,
                    updateCallback,
                    securityDiagnostics,
                    updateSecurityCallback);

                lock (m_diagnosticsCollectionLock)
                {
                    m_sessions.Add(sessionData);
                }

                if (!DiagnosticsEnabled)
                {
                    return nodeId;
                }

                LinkSessionDiagnostics(sessionNode);

                // Mark the diagnostics arrays dirty instead of rebuilding them
                // synchronously here. Rebuilding on every CreateSession is O(N) in
                // the session count, so establishing N sessions is O(N^2) - a
                // dominant connect-time cost at scale. The read paths
                // (OnBeforeReadDiagnostics / OnReadDiagnosticsArray) and the
                // periodic scan timer honor this flag and run a single fresh scan
                // when the arrays are actually read or monitored, so correctness
                // is preserved without the per-create quadratic work.
                m_forceDiagnosticsScan = true;
            }
            finally
            {
                m_host.ExitAddressSpace();
            }

            return nodeId;
        }

        /// <summary>
        /// Whether a session diagnostics node (or any other node of this manager) already
        /// uses the NodeId. Called under the address space modification lock.
        /// </summary>
        private bool IsSessionIdInUse(NodeId nodeId)
        {
            if (m_host.ContainsPredefinedNode(nodeId))
            {
                return true;
            }

            lock (m_diagnosticsCollectionLock)
            {
                foreach (SessionDiagnosticsData session in m_sessions)
                {
                    if (session.Summary.NodeId == nodeId)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Creates a value source that reads through a diagnostics read handler.
        /// </summary>
        internal static CallbackValueSource ReadThrough(DiagnosticsUpdateHandler read)
        {
            return VariableValueSource.Callback(
                (NodeCallbackContext context, BaseVariableState node, ref Variant value) =>
                    read(context.SystemContext, node, ref value),
                null);
        }

        /// <summary>
        /// Assigns a requested NodeId to the root of an instance and delegates every other
        /// node (its children) to the manager's factory.
        /// </summary>
        private sealed class RequestedRootNodeIdFactory : INodeIdFactory
        {
            public RequestedRootNodeIdFactory(INodeIdFactory inner, NodeState root, NodeId requestedId)
            {
                m_inner = inner;
                m_root = root;
                m_requestedId = requestedId;
            }

            public NodeId New(ISystemContext context, NodeState node)
            {
                return ReferenceEquals(node, m_root) ? m_requestedId : m_inner.New(context, node);
            }

            private readonly INodeIdFactory m_inner;
            private readonly NodeState m_root;
            private readonly NodeId m_requestedId;
        }

        /// <summary>
        /// Wraps the diagnostics of a session in the thread safe values of its node.
        /// </summary>
        private SessionDiagnosticsData CreateSessionDiagnosticsData(
            SessionDiagnosticsObjectState sessionNode,
            SessionDiagnosticsDataType diagnostics,
            DiagnosticsUpdateHandler updateCallback,
            SessionSecurityDiagnosticsDataType securityDiagnostics,
            DiagnosticsUpdateHandler updateSecurityCallback)
        {
            // initialize diagnostics node.
            var diagnosticsNode =
                sessionNode.CreateChild(m_host.SystemContext, QualifiedName.From(BrowseNames.SessionDiagnostics)) as
                SessionDiagnosticsVariableState;

            // wrap diagnostics in a thread safe object.
            var diagnosticsValue = new SessionDiagnosticsVariableValue(
                diagnosticsNode!,
                diagnostics,
                m_diagnosticsLock)
            {
                // must ensure the first update gets sent.
                Value = null!,
                Error = StatusCodes.BadWaitingForInitialData,
                CopyPolicy = VariableCopyPolicy.Never,
                OnBeforeRead = OnBeforeReadDiagnostics
            };
            // initialize security diagnostics node.
            var securityDiagnosticsNode =
                sessionNode.CreateChild(
                    m_host.SystemContext,
                    QualifiedName.From(BrowseNames.SessionSecurityDiagnostics)) as
                SessionSecurityDiagnosticsState;

            // wrap diagnostics in a thread safe object.
            var securityDiagnosticsValue = new SessionSecurityDiagnosticsValue(
                securityDiagnosticsNode!,
                securityDiagnostics,
                m_diagnosticsLock)
            {
                // must ensure the first update gets sent.
                Value = null!,
                Error = StatusCodes.BadWaitingForInitialData,
                CopyPolicy = VariableCopyPolicy.Never,
                OnBeforeRead = OnBeforeReadDiagnostics
            };
            SetDiagnosticsPermissions(sessionNode, diagnostics.SessionId);

            return new SessionDiagnosticsData(
                sessionNode,
                diagnosticsValue,
                updateCallback,
                securityDiagnosticsValue,
                updateSecurityCallback,
                diagnostics,
                securityDiagnostics);
        }

        /// <summary>
        /// Adds the references between a session node and the SessionsDiagnosticsSummary.
        /// </summary>
        private void LinkSessionDiagnostics(SessionDiagnosticsObjectState sessionNode)
        {
            // add reference to session summary object.
            sessionNode.AddReference(
                ReferenceTypeIds.HasComponent,
                true,
                ObjectIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary);

            // add reference from session summary object.
            SessionsDiagnosticsSummaryState summary = m_host.FindPredefinedNode<SessionsDiagnosticsSummaryState>(
                ObjectIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary);

            summary?.AddReference(ReferenceTypeIds.HasComponent, false, sessionNode.NodeId);
        }

        /// <summary>
        /// Adds the node of a registered session to the address space again after the
        /// diagnostics collection was enabled.
        /// </summary>
        /// <remarks>
        /// Disabling the collection deletes the node and its children, so a new node is
        /// created with the NodeId the session already uses as its identifier.
        /// </remarks>
        private async ValueTask<SessionDiagnosticsData> RestoreSessionDiagnosticsAsync(
            SessionDiagnosticsData sessionData,
            CancellationToken cancellationToken)
        {
            NodeId nodeId = sessionData.Summary.NodeId;
            var sessionNode = new SessionDiagnosticsObjectState(null)
            {
                ReferenceTypeId = ReferenceTypeIds.HasComponent
            };
            sessionNode.Create(m_host.SystemContext, default, sessionData.Summary.BrowseName, default, true);
            sessionNode.NodeId = nodeId;

            await m_host.AddPredefinedNodeAsync(sessionNode, cancellationToken).ConfigureAwait(false);
            LinkSessionDiagnostics(sessionNode);

            return CreateSessionDiagnosticsData(
                sessionNode,
                sessionData.Diagnostics,
                sessionData.UpdateCallback,
                sessionData.SecurityDiagnostics,
                sessionData.SecurityUpdateCallback);
        }

        /// <inheritdoc/>
        public async ValueTask DeleteSessionDiagnosticsAsync(
            ServerSystemContext systemContext,
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                lock (m_diagnosticsCollectionLock)
                {
                    for (int ii = 0; ii < m_sessions.Count; ii++)
                    {
                        SessionDiagnosticsObjectState summary = m_sessions[ii].Summary;
                        if (summary.NodeId == nodeId)
                        {
                            m_sessions.RemoveAt(ii);
                            m_forceDiagnosticsScan = true;
                            break;
                        }
                    }
                }

                // release the server lock if it is being held.
                m_host.ReleaseServerLock(nodeId);
            }
            finally
            {
                m_host.ExitAddressSpace();
            }

            await m_host.DeleteNodeAsync(m_host.SystemContext, nodeId, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async ValueTask<NodeId> CreateSubscriptionDiagnosticsAsync(
            ServerSystemContext systemContext,
            SubscriptionDiagnosticsDataType diagnostics,
            DiagnosticsUpdateHandler updateCallback,
            CancellationToken cancellationToken = default)
        {
            NodeId nodeId = default;

            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(cancellationToken)
                .ConfigureAwait(false);
            SubscriptionDiagnosticsState? tempDiagnosticsNode = null;
            try
            {
                tempDiagnosticsNode = new SubscriptionDiagnosticsState(null);
                SubscriptionDiagnosticsState diagnosticsNode = tempDiagnosticsNode;
                var browseName = QualifiedName.From(
                    diagnostics.SubscriptionId.ToString(CultureInfo.InvariantCulture));

                if (DiagnosticsEnabled)
                {
                    // create a new instance and assign ids.
                    nodeId = await m_host.CreateNodeAsync(
                        m_host.SystemContext,
                        default,
                        ReferenceTypeIds.HasComponent,
                        browseName,
                        diagnosticsNode,
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // like the session nodes, the subscription node is not part of the
                    // address space while the collection is disabled; assign the ids so
                    // that the node can be added when the collection is enabled.
                    diagnosticsNode.ReferenceTypeId = ReferenceTypeIds.HasComponent;
                    diagnosticsNode.Create(m_host.SystemContext, default, browseName, default, true);
                    m_host.SystemContext.AssignInstanceNodeId(diagnosticsNode);
                    nodeId = diagnosticsNode.NodeId;
                }
                tempDiagnosticsNode = null; // ownership transferred to the subscription registration

                SubscriptionDiagnosticsData subscriptionData = CreateSubscriptionDiagnosticsData(
                    diagnosticsNode, diagnostics, updateCallback);
                lock (m_diagnosticsCollectionLock)
                {
                    m_subscriptions.Add(subscriptionData);
                }

                if (!DiagnosticsEnabled)
                {
                    return nodeId;
                }

                LinkSubscriptionDiagnostics(diagnosticsNode, diagnostics);

                // Mark the diagnostics arrays dirty rather than rebuilding them
                // synchronously on every CreateSubscription (O(N) per call, hence
                // O(N^2) over N subscriptions). The read paths and periodic scan
                // timer run a single fresh scan on demand, honoring this flag.
                m_forceDiagnosticsScan = true;
            }
            finally
            {
                m_host.ExitAddressSpace();
            }

            return nodeId;
        }

        /// <summary>
        /// Wraps the diagnostics of a subscription in the thread safe value of its node.
        /// </summary>
        private SubscriptionDiagnosticsData CreateSubscriptionDiagnosticsData(
            SubscriptionDiagnosticsState diagnosticsNode,
            SubscriptionDiagnosticsDataType diagnostics,
            DiagnosticsUpdateHandler updateCallback)
        {
            // wrap diagnostics in a thread safe object.
            var diagnosticsValue = new SubscriptionDiagnosticsValue(
                diagnosticsNode,
                diagnostics,
                m_diagnosticsLock)
            {
                CopyPolicy = VariableCopyPolicy.Never,
                OnBeforeRead = OnBeforeReadDiagnostics,

                // must ensure the first update gets sent.
                Value = null!,
                Error = StatusCodes.BadWaitingForInitialData
            };
            SetDiagnosticsPermissions(diagnosticsNode, diagnostics.SessionId);

            return new SubscriptionDiagnosticsData(diagnosticsValue, updateCallback, diagnostics);
        }

        private void SetDiagnosticsPermissions(NodeState node, NodeId ownerSessionId)
        {
            node.OnReadUserRolePermissions =
                (context, currentNode, ref value) =>
                    OnReadUserRolePermissions(context, currentNode, ownerSessionId, ref value);

            var children = new List<BaseInstanceState>();
            node.GetChildren(m_host.SystemContext, children);
            foreach (BaseInstanceState child in children)
            {
                SetDiagnosticsPermissions(child, ownerSessionId);
            }
        }

        /// <summary>
        /// Adds the references between a subscription node, the SubscriptionDiagnosticsArray
        /// and the node of the session that owns the subscription.
        /// </summary>
        private void LinkSubscriptionDiagnostics(
            SubscriptionDiagnosticsState diagnosticsNode,
            SubscriptionDiagnosticsDataType diagnostics)
        {
            // add reference to subscription array.
            diagnosticsNode.AddReference(
                ReferenceTypeIds.HasComponent,
                true,
                VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray);

            // add reference from subscription array.
            SubscriptionDiagnosticsArrayState? array = m_host.FindPredefinedNode<SubscriptionDiagnosticsArrayState>(
                VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray);

            array?.AddReference(ReferenceTypeIds.HasComponent, false, diagnosticsNode.NodeId);

            if (!diagnostics.SessionId.IsNull)
            {
                // add reference to session subscription array.
                SessionDiagnosticsObjectState? sessionNode = m_host.FindPredefinedNode<SessionDiagnosticsObjectState>(
                    diagnostics.SessionId);
                SubscriptionDiagnosticsArrayState? sessionArray = GetSessionSubscriptionDiagnosticsArray(sessionNode);
                if (sessionArray != null)
                {
                    sessionArray.AddReference(ReferenceTypeIds.HasComponent, false, diagnosticsNode.NodeId);
                    diagnosticsNode.AddReference(
                        ReferenceTypeIds.HasComponent,
                        true,
                        sessionArray.NodeId);
                }
            }
        }

        private SubscriptionDiagnosticsArrayState? GetSessionSubscriptionDiagnosticsArray(
            SessionDiagnosticsObjectState? sessionNode)
        {
            return sessionNode == null
                ? null
                : (SubscriptionDiagnosticsArrayState?)sessionNode.CreateChild(
                    m_host.SystemContext,
                    QualifiedName.From(BrowseNames.SubscriptionDiagnosticsArray))!;
        }

        internal void RelinkSubscriptionDiagnostics(
            NodeId diagnosticsNodeId,
            NodeId oldSessionId,
            NodeId newSessionId)
        {
            SubscriptionDiagnosticsState? diagnosticsNode =
                m_host.FindPredefinedNode<SubscriptionDiagnosticsState>(diagnosticsNodeId);
            if (diagnosticsNode == null)
            {
                return;
            }

            SessionDiagnosticsObjectState? oldSession =
                m_host.FindPredefinedNode<SessionDiagnosticsObjectState>(oldSessionId);
            SubscriptionDiagnosticsArrayState? oldArray = GetSessionSubscriptionDiagnosticsArray(oldSession);
            if (oldArray != null)
            {
                oldArray.RemoveReference(ReferenceTypeIds.HasComponent, false, diagnosticsNodeId);
                diagnosticsNode.RemoveReference(
                    ReferenceTypeIds.HasComponent,
                    true,
                    oldArray.NodeId);
            }

            SessionDiagnosticsObjectState? newSession =
                m_host.FindPredefinedNode<SessionDiagnosticsObjectState>(newSessionId);
            SubscriptionDiagnosticsArrayState? newArray = GetSessionSubscriptionDiagnosticsArray(newSession);
            newArray?.AddReference(ReferenceTypeIds.HasComponent, false, diagnosticsNodeId);
            if (newArray != null)
            {
                diagnosticsNode.AddReference(ReferenceTypeIds.HasComponent, true, newArray.NodeId);
            }

            SetDiagnosticsPermissions(diagnosticsNode, newSessionId);
        }

        /// <summary>
        /// Adds the node of a registered subscription to the address space again after
        /// the diagnostics collection was enabled.
        /// </summary>
        private async ValueTask<SubscriptionDiagnosticsData> RestoreSubscriptionDiagnosticsAsync(
            SubscriptionDiagnosticsData subscriptionData,
            CancellationToken cancellationToken)
        {
            SubscriptionDiagnosticsState previousNode = subscriptionData.Value.Variable;
            var diagnosticsNode = new SubscriptionDiagnosticsState(null)
            {
                ReferenceTypeId = ReferenceTypeIds.HasComponent
            };
            diagnosticsNode.Create(m_host.SystemContext, default, previousNode.BrowseName, default, true);
            diagnosticsNode.NodeId = previousNode.NodeId;

            await m_host.AddPredefinedNodeAsync(diagnosticsNode, cancellationToken).ConfigureAwait(false);
            LinkSubscriptionDiagnostics(diagnosticsNode, subscriptionData.Diagnostics);

            return CreateSubscriptionDiagnosticsData(
                diagnosticsNode,
                subscriptionData.Diagnostics,
                subscriptionData.UpdateCallback);
        }

        /// <inheritdoc/>
        public async ValueTask DeleteSubscriptionDiagnosticsAsync(
            ServerSystemContext systemContext,
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                lock (m_diagnosticsCollectionLock)
                {
                    for (int ii = 0; ii < m_subscriptions.Count; ii++)
                    {
                        SubscriptionDiagnosticsData diagnostics = m_subscriptions[ii];
                        if (diagnostics.Value.Variable.NodeId == nodeId)
                        {
                            m_subscriptions.RemoveAt(ii);
                            m_forceDiagnosticsScan = true;
                            break;
                        }
                    }
                }
            }
            finally
            {
                m_host.ExitAddressSpace();
            }

            await m_host.DeleteNodeAsync(m_host.SystemContext, nodeId, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Updates the server diagnostics summary structure.
        /// </summary>
        private bool UpdateServerDiagnosticsSummary()
        {
            // get the latest snapshot.
            Variant value = default;

            ServiceResult result = m_serverDiagnosticsCallback!(
                m_host.SystemContext,
                m_serverDiagnostics!.Variable,
                ref value);

            ServerDiagnosticsSummaryDataType newValue = value.GetStructure<ServerDiagnosticsSummaryDataType>();

            // check for changes.
            if (Utils.IsEqual(newValue, m_serverDiagnostics.Value))
            {
                return false;
            }

            m_serverDiagnostics.Error = null;

            // check for bad value.
            if (ServiceResult.IsNotBad(result) && newValue == null)
            {
                result = StatusCodes.BadOutOfService;
            }

            // check for bad result.
            if (ServiceResult.IsBad(result))
            {
                m_serverDiagnostics.Error = result;
                newValue = null!;
            }

            // update the value.
            m_serverDiagnostics.Value = newValue!;
            m_serverDiagnostics.Timestamp = DateTime.UtcNow;

            // notify any monitored items.
            m_serverDiagnostics.ChangesComplete(m_host.SystemContext);

            return true;
        }

        /// <summary>
        /// Updates the session diagnostics summary structure.
        /// </summary>
        private bool UpdateSessionDiagnostics(
            ISystemContext context,
            SessionDiagnosticsData diagnostics,
            SessionDiagnosticsDataType[] sessionArray,
            int index)
        {
            // get the latest snapshot.
            Variant value = default;

            ServiceResult result = diagnostics.UpdateCallback(
                m_host.SystemContext,
                diagnostics.Value.Variable,
                ref value);

            SessionDiagnosticsDataType newValue = value.GetStructure<SessionDiagnosticsDataType>();

            sessionArray[index] = newValue;

            if ((context != null) && (sessionArray?[index] != null))
            {
                FilterOutUnAuthorized(sessionArray, newValue.SessionId, context, index);
            }

            // check for changes.
            if (Utils.IsEqual(newValue, diagnostics.Value.Value))
            {
                return false;
            }

            diagnostics.Value.Error = null;

            // check for bad value.
            if (ServiceResult.IsNotBad(result) && newValue == null)
            {
                result = StatusCodes.BadOutOfService;
            }

            // check for bad result.
            if (ServiceResult.IsBad(result))
            {
                diagnostics.Value.Error = result;
                newValue = null!;
            }

            // update the value.
            diagnostics.Value.Value = newValue!;
            diagnostics.Value.Timestamp = DateTime.UtcNow;

            // notify any monitored items.
            diagnostics.Value.ChangesComplete(m_host.SystemContext);

            return true;
        }

        /// <summary>
        /// Updates the session diagnostics summary structure.
        /// </summary>
        private bool UpdateSessionSecurityDiagnostics(
            ISystemContext context,
            SessionDiagnosticsData diagnostics,
            SessionSecurityDiagnosticsDataType[] sessionArray,
            int index)
        {
            // get the latest snapshot.
            Variant value = default;

            ServiceResult result = diagnostics.SecurityUpdateCallback(
                m_host.SystemContext,
                diagnostics.SecurityValue.Variable,
                ref value);

            SessionSecurityDiagnosticsDataType newValue = value.GetStructure<SessionSecurityDiagnosticsDataType>();

            sessionArray[index] = newValue;

            if ((context != null) && (sessionArray?[index] != null))
            {
                FilterOutUnAuthorized(sessionArray, newValue.SessionId, context, index);
            }

            // check for changes.
            if (Utils.IsEqual(newValue, diagnostics.SecurityValue.Value))
            {
                return false;
            }

            diagnostics.SecurityValue.Error = null;

            // check for bad value.
            if (ServiceResult.IsNotBad(result) && newValue == null)
            {
                result = StatusCodes.BadOutOfService;
            }

            // check for bad result.
            if (ServiceResult.IsBad(result))
            {
                diagnostics.SecurityValue.Error = result;
                newValue = null!;
            }

            // update the value.
            diagnostics.SecurityValue.Value = newValue!;
            diagnostics.SecurityValue.Timestamp = DateTime.UtcNow;

            // notify any monitored items.
            diagnostics.SecurityValue.ChangesComplete(m_host.SystemContext);

            return true;
        }

        /// <summary>
        /// Updates the subscription diagnostics summary structure.
        /// </summary>
        private bool UpdateSubscriptionDiagnostics(
            ISystemContext context,
            SubscriptionDiagnosticsData diagnostics,
            SubscriptionDiagnosticsDataType[] subscriptionArray,
            int index)
        {
            // get the latest snapshot.
            Variant value = default;

            ServiceResult result = diagnostics.UpdateCallback(
                m_host.SystemContext,
                diagnostics.Value.Variable,
                ref value);

            SubscriptionDiagnosticsDataType newValue = value.GetStructure<SubscriptionDiagnosticsDataType>();

            subscriptionArray[index] = newValue;

            if ((context != null) && (subscriptionArray?[index] != null))
            {
                FilterOutUnAuthorized(subscriptionArray, newValue.SessionId, context, index);
            }

            // check for changes.
            if (Utils.IsEqual(newValue, diagnostics.Value.Value))
            {
                return false;
            }

            diagnostics.Value.Error = null;

            // check for bad value.
            if (ServiceResult.IsNotBad(result) && newValue == null)
            {
                result = StatusCodes.BadOutOfService;
            }

            // check for bad result.
            if (ServiceResult.IsBad(result))
            {
                diagnostics.Value.Error = result;
                newValue = null!;
            }

            // update the value.
            diagnostics.Value.Value = newValue!;
            diagnostics.Value.Timestamp = DateTime.UtcNow;

            // notify any monitored items.
            diagnostics.Value.ChangesComplete(m_host.SystemContext);

            return true;
        }

        /// <summary>
        /// Filter out the members which correspond to users that are not allowed to see their contents
        /// Current user is allowed to read its data, together with users which have permissions
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private static void FilterOutUnAuthorized<T>(
            IList<T> list,
            NodeId sessionId,
            ISystemContext context,
            int index)
        {
            NodeId curSession = (context as ISessionSystemContext)?.SessionId ?? default;
            if ((sessionId != curSession) &&
                !HasApplicationSecureAdminAccess(context))
            {
                list[index] = default!;
            }
        }

        /// <summary>
        /// Set custom role permissions for desired node
        /// </summary>
        internal ServiceResult OnReadUserRolePermissions(
            ISystemContext context,
            NodeState node,
            ref ArrayOf<RolePermissionType> value)
        {
            return OnReadUserRolePermissions(context, node, node.NodeId, ref value);
        }

        private ServiceResult OnReadUserRolePermissions(
            ISystemContext context,
            NodeState node,
            NodeId ownerSessionId,
            ref ArrayOf<RolePermissionType> value)
        {
            bool adminUser;
            PermissionType nonAdminPermissions = PermissionType.None;

            if (node.NodeId == VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary)
            {
                adminUser = HasApplicationSecureAdminAccess(context);
            }
            else if (node.NodeId == VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray)
            {
                // Part 5 6.3.5: a Session may see its own diagnostics. Every Session may browse
                // the server wide array: each subscription node carries the permissions of its
                // owning Session, so Browse returns only the subscriptions the caller may see.
                // The array value holds all subscriptions and stays readable for administrators.
                adminUser = HasApplicationSecureAdminAccess(context);
                nonAdminPermissions = PermissionType.Browse;
            }
            else
            {
                // allow Session to see own session diagnostics
                NodeId curSession = (context as ISessionSystemContext)?.SessionId ?? default;
                adminUser = (!ownerSessionId.IsNull && ownerSessionId == curSession) ||
                    (!curSession.IsNull && node.NodeId == curSession) ||
                    HasApplicationSecureAdminAccess(context);
            }

            if (adminUser)
            {
                IEnumerable<RolePermissionType> rolePermissionTypes =
                    from roleId in s_kWellKnownRoles
                    select new RolePermissionType
                    {
                        RoleId = roleId,
                        Permissions = (uint)(
                            PermissionType.Browse |
                            PermissionType.Read |
                            PermissionType.ReadRolePermissions |
                            PermissionType.ReceiveEvents)
                    };

                value = [.. rolePermissionTypes];
            }
            else
            {
                IEnumerable<RolePermissionType> rolePermissionTypes =
                    from roleId in s_kWellKnownRoles
                    select new RolePermissionType
                    {
                        RoleId = roleId,
                        Permissions = (uint)nonAdminPermissions
                    };

                value = [.. rolePermissionTypes];
            }
            return ServiceResult.Good;
        }

        /// <summary>
        /// Does a scan before the diagnostics are read.
        /// </summary>
        internal void OnBeforeReadDiagnostics(
            ISystemContext context,
            BaseVariableValue variable,
            NodeState component)
        {
            lock (m_diagnosticsLock)
            {
                if (!DiagnosticsEnabled)
                {
                    return;
                }

                if (!m_forceDiagnosticsScan &&
                    m_timeProvider.GetElapsedTime(m_lastDiagnosticsScanTimestamp) <
                        TimeSpan.FromSeconds(1))
                {
                    return;
                }

                DoScan(true);
            }
        }

        /// <summary>
        /// Does a scan before the diagnostics are read.
        /// </summary>
        internal ServiceResult OnReadDiagnosticsArray(
            ISystemContext context,
            NodeState node,
            ref Variant value)
        {
            lock (m_diagnosticsLock)
            {
                if (!DiagnosticsEnabled)
                {
                    // Part 5 §6.3.3: static diagnostic nodes are not readable while the
                    // collection is disabled.
                    return StatusCodes.BadNotReadable;
                }

                if (!m_forceDiagnosticsScan &&
                    m_timeProvider.GetElapsedTime(m_lastDiagnosticsScanTimestamp) <
                        TimeSpan.FromSeconds(1))
                {
                    // diagnostic nodes already scanned.
                    return ServiceResult.Good;
                }

                if (node.NodeId ==
                    VariableIds
                        .Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray)
                {
                    // read session diagnostics.
                    SessionDiagnosticsData[] sessions;
                    lock (m_diagnosticsCollectionLock)
                    {
                        sessions = [.. m_sessions];
                    }
                    var sessionArray = new SessionDiagnosticsDataType[sessions.Length];

                    for (int ii = 0; ii < sessions.Length; ii++)
                    {
                        SessionDiagnosticsData diagnostics = sessions[ii];
                        UpdateSessionDiagnostics(context, diagnostics, sessionArray, ii);
                    }

                    value = Variant.FromStructure(sessionArray.Where(s => s != null).ToArrayOf());
                }
                else if (node.NodeId ==
                    VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionSecurityDiagnosticsArray)
                {
                    // read session security diagnostics.
                    SessionDiagnosticsData[] sessions;
                    lock (m_diagnosticsCollectionLock)
                    {
                        sessions = [.. m_sessions];
                    }
                    var sessionSecurityArray = new SessionSecurityDiagnosticsDataType[sessions.Length];

                    for (int ii = 0; ii < sessions.Length; ii++)
                    {
                        UpdateSessionSecurityDiagnostics(
                            context,
                            sessions[ii],
                            sessionSecurityArray,
                            ii);
                    }
                    value = Variant.FromStructure(sessionSecurityArray.Where(s => s != null).ToArrayOf());
                }
                else if (node.NodeId == VariableIds
                    .Server_ServerDiagnostics_SubscriptionDiagnosticsArray)
                {
                    // read subscription diagnostics.
                    SubscriptionDiagnosticsData[] subscriptions;
                    lock (m_diagnosticsCollectionLock)
                    {
                        subscriptions = [.. m_subscriptions];
                    }
                    var subscriptionArray = new SubscriptionDiagnosticsDataType[subscriptions.Length];

                    for (int ii = 0; ii < subscriptions.Length; ii++)
                    {
                        UpdateSubscriptionDiagnostics(
                            context,
                            subscriptions[ii],
                            subscriptionArray,
                            ii);
                    }
                    value = Variant.FromStructure(subscriptionArray.Where(s => s != null).ToArrayOf());
                }

                return ServiceResult.Good;
            }
        }

        /// <summary>
        /// Determine if the impersonated user has admin access.
        /// </summary>
        /// <exception cref="ServiceResultException"/>
        private static bool HasApplicationSecureAdminAccess(ISystemContext context)
        {
            return ServiceResult.IsGood(
                RoleAuthorizationGate.Check(context, ServerAuthorizationDecision.DiagnosticsRead));
        }

        /// <summary>
        /// Reports notifications for any monitored diagnostic nodes.
        /// </summary>
        private void DoScan(object? alwaysUpdateArrays)
        {
            try
            {
                lock (m_diagnosticsLock)
                {
                    if (!DiagnosticsEnabled || m_doScanBusy)
                    {
                        return;
                    }

                    try
                    {
                        m_doScanBusy = true;
                        SessionDiagnosticsData[] sessions;
                        SubscriptionDiagnosticsData[] subscriptions;
                        lock (m_diagnosticsCollectionLock)
                        {
                            m_forceDiagnosticsScan = false;
                            sessions = [.. m_sessions];
                            subscriptions = [.. m_subscriptions];
                        }

                        m_lastDiagnosticsScanTimestamp = m_timeProvider.GetTimestamp();

                        // update server diagnostics.
                        UpdateServerDiagnosticsSummary();

                        // update session diagnostics.
                        bool sessionsChanged = alwaysUpdateArrays != null;
                        var sessionArray = new SessionDiagnosticsDataType[sessions.Length];

                        for (int ii = 0; ii < sessions.Length; ii++)
                        {
                            SessionDiagnosticsData diagnostics = sessions[ii];

                            if (UpdateSessionDiagnostics(null!, diagnostics, sessionArray, ii))
                            {
                                sessionsChanged = true;
                            }
                        }

                        // check of the session diagnostics array node needs to be updated.
                        SessionDiagnosticsArrayState sessionsNode = m_host.FindPredefinedNode<SessionDiagnosticsArrayState>(
                            VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray);

                        if (sessionsNode != null &&
                            (
                                sessionsNode.Value.IsNull ||
                                StatusCode.IsBad(sessionsNode.StatusCode) ||
                                sessionsChanged))
                        {
                            sessionsNode.Value = sessionArray;
                            sessionsNode.ClearChangeMasks(m_host.SystemContext, false);
                        }

                        bool sessionsSecurityChanged = alwaysUpdateArrays != null;
                        var sessionSecurityArray = new SessionSecurityDiagnosticsDataType[sessions.Length];

                        for (int ii = 0; ii < sessions.Length; ii++)
                        {
                            SessionDiagnosticsData diagnostics = sessions[ii];

                            if (UpdateSessionSecurityDiagnostics(
                                null!,
                                diagnostics,
                                sessionSecurityArray,
                                ii))
                            {
                                sessionsSecurityChanged = true;
                            }
                        }

                        // check of the array node needs to be updated.
                        SessionSecurityDiagnosticsArrayState sessionsSecurityNode
                            = m_host.FindPredefinedNode<SessionSecurityDiagnosticsArrayState>(
                            VariableIds
                                .Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionSecurityDiagnosticsArray);

                        if (sessionsSecurityNode != null &&
                            (
                                sessionsSecurityNode.Value.IsNull ||
                                StatusCode.IsBad(sessionsSecurityNode.StatusCode) ||
                                sessionsSecurityChanged)
                            )
                        {
                            sessionsSecurityNode.Value = sessionSecurityArray;
                            sessionsSecurityNode.ClearChangeMasks(m_host.SystemContext, false);
                        }

                        bool subscriptionsChanged = alwaysUpdateArrays != null;
                        var subscriptionArray = new SubscriptionDiagnosticsDataType[subscriptions.Length];

                        for (int ii = 0; ii < subscriptions.Length; ii++)
                        {
                            SubscriptionDiagnosticsData diagnostics = subscriptions[ii];

                            if (UpdateSubscriptionDiagnostics(
                                null!,
                                diagnostics,
                                subscriptionArray,
                                ii))
                            {
                                subscriptionsChanged = true;
                            }
                        }

                        // check of the subscription node needs to be updated.
                        SubscriptionDiagnosticsArrayState subscriptionsNode
                            = m_host.FindPredefinedNode<SubscriptionDiagnosticsArrayState>(
                            VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray);

                        if (subscriptionsNode != null &&
                            (
                                subscriptionsNode.Value.IsNull ||
                                StatusCode.IsBad(subscriptionsNode.StatusCode) ||
                                subscriptionsChanged))
                        {
                            subscriptionsNode.Value = subscriptionArray;
                            subscriptionsNode.ClearChangeMasks(m_host.SystemContext, false);
                        }

                        for (int ii = 0; ii < sessions.Length; ii++)
                        {
                            SessionDiagnosticsData diagnostics = sessions[ii];
                            var subscriptionDiagnosticsArray
                                = new List<SubscriptionDiagnosticsDataType>();

                            NodeId sessionId = diagnostics.Summary.NodeId;

                            for (int jj = 0; jj < subscriptions.Length; jj++)
                            {
                                SubscriptionDiagnosticsData subscriptionDiagnostics
                                    = subscriptions[jj];

                                if (subscriptionDiagnostics.Value.Value == null)
                                {
                                    continue;
                                }

                                if (subscriptionDiagnostics.Value.Value.SessionId != sessionId)
                                {
                                    continue;
                                }

                                subscriptionDiagnosticsArray.Add(
                                    subscriptionDiagnostics.Value.Value);
                            }

                            // update session subscription array.
                            subscriptionsNode = (SubscriptionDiagnosticsArrayState?)
                                diagnostics.Summary.CreateChild(
                                    m_host.SystemContext,
                                    QualifiedName.From(BrowseNames.SubscriptionDiagnosticsArray))!;

                            if (subscriptionsNode != null &&
                                (
                                    subscriptionsNode.Value.IsNull ||
                                    StatusCode.IsBad(subscriptionsNode.StatusCode) ||
                                    subscriptionsChanged))
                            {
                                subscriptionsNode.Value = [.. subscriptionDiagnosticsArray];
                                subscriptionsNode.ClearChangeMasks(m_host.SystemContext, false);
                            }
                        }
                    }
                    finally
                    {
                        m_doScanBusy = false;
                    }
                }
            }
            catch (Exception e)
            {
                m_logger.UnexpectedErrorDuringDiagnosticsScan(e);
            }
        }

        /// <summary>
        /// Called by the host after creating a MonitoredItem.
        /// </summary>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        internal void OnMonitoredItemCreated(
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            // check if the variable needs to be sampled.
            if (monitoredItem.AttributeId == Attributes.Value &&
                handle.Node is BaseVariableState variable &&
                variable.MinimumSamplingInterval > 0)
            {
                CreateSampledItem(monitoredItem.SamplingInterval, monitoredItem);
            }

            // check if diagnostics collection needs to be turned one.
            if (IsDiagnosticsNode(handle.Node))
            {
                monitoredItem.AlwaysReportUpdates = IsDiagnosticsStructureNode(handle.Node);

                if (UpdateDiagnosticsMonitoring(MonitoringMode.Disabled, monitoredItem.MonitoringMode))
                {
                    DoScan(true);
                }
            }
        }

        /// <summary>
        /// Called by the host after deleting a MonitoredItem.
        /// </summary>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        internal void OnMonitoredItemDeleted(
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            // check if diagnostics collection needs to be turned off.
            if (IsDiagnosticsNode(handle.Node) &&
                monitoredItem.MonitoringMode != MonitoringMode.Disabled &&
                UpdateDiagnosticsMonitoring(monitoredItem.MonitoringMode, MonitoringMode.Disabled))
            {
                DoScan(true);
            }

            // check if sampling needs to be turned off.
            if (monitoredItem.AttributeId == Attributes.Value &&
                handle.Node is BaseVariableState variable &&
                variable.MinimumSamplingInterval > 0)
            {
                DeleteSampledItem(monitoredItem);
            }
        }

        /// <summary>
        /// Called by the host after changing the MonitoringMode for a MonitoredItem.
        /// </summary>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="previousMode">The previous monitoring mode.</param>
        /// <param name="monitoringMode">The current monitoring mode.</param>
        internal void OnMonitoringModeChanged(
            NodeHandle handle,
            MonitoringMode previousMode,
            MonitoringMode monitoringMode)
        {
            if (IsDiagnosticsNode(handle.Node) &&
                UpdateDiagnosticsMonitoring(previousMode, monitoringMode) &&
                previousMode == MonitoringMode.Disabled)
            {
                DoScan(true);
            }
        }

        /// <summary>
        /// Updates the active diagnostics-monitor count and reports whether periodic scanning remains enabled.
        /// </summary>
        private bool UpdateDiagnosticsMonitoring(MonitoringMode previousMode, MonitoringMode monitoringMode)
        {
            lock (m_diagnosticsLock)
            {
                if (m_diagnosticsDisposed)
                {
                    return false;
                }
                if (previousMode != MonitoringMode.Disabled)
                {
                    m_diagnosticsMonitoringCount--;
                }
                if (monitoringMode != MonitoringMode.Disabled)
                {
                    m_diagnosticsMonitoringCount++;
                }
                UpdateDiagnosticsScanTimer();
                return m_diagnosticsScanTimer != null;
            }
        }

        /// <summary>
        /// Runs the scan timer only while diagnostics are enabled, monitored and not disposed.
        /// </summary>
        private void UpdateDiagnosticsScanTimer()
        {
            if (!m_diagnosticsDisposed && DiagnosticsEnabled && m_diagnosticsMonitoringCount > 0)
            {
                m_diagnosticsScanTimer ??= m_timeProvider.CreateTimer(
                    DoScan,
                    null,
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(1));
            }
            else
            {
                m_diagnosticsScanTimer?.Dispose();
                m_diagnosticsScanTimer = null;
            }
        }

        /// <summary>
        /// Stores the callback information for a session diagnostics structures.
        /// </summary>
        private class SessionDiagnosticsData
        {
            public SessionDiagnosticsData(
                SessionDiagnosticsObjectState summary,
                SessionDiagnosticsVariableValue value,
                DiagnosticsUpdateHandler updateCallback,
                SessionSecurityDiagnosticsValue securityValue,
                DiagnosticsUpdateHandler securityUpdateCallback,
                SessionDiagnosticsDataType diagnostics,
                SessionSecurityDiagnosticsDataType securityDiagnostics)
            {
                Summary = summary;
                Value = value;
                UpdateCallback = updateCallback;
                SecurityValue = securityValue;
                SecurityUpdateCallback = securityUpdateCallback;
                Diagnostics = diagnostics;
                SecurityDiagnostics = securityDiagnostics;
            }

            public SessionDiagnosticsObjectState Summary;
            public SessionDiagnosticsVariableValue Value;
            public DiagnosticsUpdateHandler UpdateCallback;
            public SessionSecurityDiagnosticsValue SecurityValue;
            public DiagnosticsUpdateHandler SecurityUpdateCallback;
            public SessionDiagnosticsDataType Diagnostics;
            public SessionSecurityDiagnosticsDataType SecurityDiagnostics;
        }

        /// <summary>
        /// Stores the callback information for a subscription diagnostics structure.
        /// </summary>
        private class SubscriptionDiagnosticsData
        {
            public SubscriptionDiagnosticsData(
                SubscriptionDiagnosticsValue value,
                DiagnosticsUpdateHandler updateCallback,
                SubscriptionDiagnosticsDataType diagnostics)
            {
                Value = value;
                UpdateCallback = updateCallback;
                Diagnostics = diagnostics;
            }

            public SubscriptionDiagnosticsValue Value;
            public DiagnosticsUpdateHandler UpdateCallback;
            public SubscriptionDiagnosticsDataType Diagnostics;
        }

        /// <summary>
        /// Creates a new sampled item.
        /// </summary>
        private void CreateSampledItem(
            double samplingInterval,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            lock (m_diagnosticsLock)
            {
                if (m_diagnosticsDisposed)
                {
                    return;
                }
                m_sampledItems.TryAdd(monitoredItem.Id, monitoredItem);
                m_samplingTimer ??= m_timeProvider.CreateTimer(
                    DoSample,
                    null,
                    TimeSpan.FromMilliseconds(m_minimumSamplingInterval),
                    TimeSpan.FromMilliseconds(m_minimumSamplingInterval));
            }
        }

        /// <summary>
        /// Deletes a sampled item.
        /// </summary>
        private void DeleteSampledItem(ISampledDataChangeMonitoredItem monitoredItem)
        {
            lock (m_diagnosticsLock)
            {
                m_sampledItems.TryRemove(monitoredItem.Id, out _);
                if (m_sampledItems.IsEmpty && m_samplingTimer != null)
                {
                    m_samplingTimer.Dispose();
                    m_samplingTimer = null;
                }
            }
        }

        /// <summary>
        /// Polls each monitored item which requires sample.
        /// </summary>
        private void DoSample(object? state)
        {
            try
            {
                lock (m_diagnosticsLock)
                {
                    if (m_diagnosticsDisposed)
                    {
                        return;
                    }
                    foreach (KeyValuePair<uint, ISampledDataChangeMonitoredItem> kvp in m_sampledItems)
                    {
                        ISampledDataChangeMonitoredItem monitoredItem = kvp.Value;

                        // get the handle.
                        if (monitoredItem.ManagerHandle is not { } handle)
                        {
                            continue;
                        }

                        // check if it is time to sample.
                        if (monitoredItem.TimeToNextSample > m_minimumSamplingInterval)
                        {
                            continue;
                        }

                        // read the value.
                        var value = new DataValue();

                        ServiceResult error = handle.Node.ReadAttribute(
                            m_host.SystemContext,
                            monitoredItem.AttributeId,
                            monitoredItem.IndexRange,
                            monitoredItem.DataEncoding,
                            ref value);

                        if (ServiceResult.IsBad(error))
                        {
                            value = DataValue.FromStatusCode(error.StatusCode);
                        }

                        value = value.WithServerTimestamp(DateTime.UtcNow);

                        // queue the value.
                        monitoredItem.QueueValue(value, error);
                    }
                }
            }
            catch (Exception e)
            {
                m_logger.UnexpectedErrorDuringDiagnosticsScan(e);
            }
        }

        private readonly IServerNodeManagerHost m_host;
        private readonly ILogger m_logger;
        private readonly SemaphoreSlim m_diagnosticsTransitionSemaphore = new(1, 1);
        private readonly Lock m_diagnosticsLock = new();

        /// <summary>
        /// Protects membership snapshots of session and subscription diagnostics.
        /// </summary>
        private readonly Lock m_diagnosticsCollectionLock = new();
        private readonly TimeProvider m_timeProvider;
        private ITimer? m_diagnosticsScanTimer;
        private int m_diagnosticsMonitoringCount;

        /// <summary>
        /// Prevents diagnostics monitoring from restarting after disposal.
        /// </summary>
        private bool m_diagnosticsDisposed;
        private bool m_doScanBusy;
        private long m_lastDiagnosticsScanTimestamp;

        /// <summary>
        /// Requests a fresh diagnostics scan after collection membership changes.
        /// </summary>
        private volatile bool m_forceDiagnosticsScan = true;
        private ServerDiagnosticsSummaryValue? m_serverDiagnostics;
        private DiagnosticsUpdateHandler? m_serverDiagnosticsCallback;
        private readonly List<SessionDiagnosticsData> m_sessions;
        private readonly List<SubscriptionDiagnosticsData> m_subscriptions;
        private ITimer? m_samplingTimer;
        private readonly ConcurrentDictionary<uint, ISampledDataChangeMonitoredItem> m_sampledItems;
        private readonly double m_minimumSamplingInterval;

        private static readonly NodeId[] s_kWellKnownRoles =
        [
            ObjectIds.WellKnownRole_Anonymous,
            ObjectIds.WellKnownRole_AuthenticatedUser,
            ObjectIds.WellKnownRole_TrustedApplication,
            ObjectIds.WellKnownRole_ConfigureAdmin,
            ObjectIds.WellKnownRole_Engineer,
            ObjectIds.WellKnownRole_Observer,
            ObjectIds.WellKnownRole_Operator,
            ObjectIds.WellKnownRole_SecurityAdmin,
            ObjectIds.WellKnownRole_Supervisor
        ];
    }
}
