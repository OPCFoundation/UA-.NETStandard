// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Service-dispatch surface of <see cref="MasterNodeManager"/>: the OPC UA session
    /// service entry points and the protected helpers derived classes build on. The
    /// implementations live in <see cref="NodeManagerServiceDispatcher"/>, which reads
    /// the routing snapshot and never touches lifecycle coordination state; the members
    /// here stay on <see cref="MasterNodeManager"/> so overrides, protected access, and
    /// the public API surface are unchanged.
    /// </summary>
    public partial class MasterNodeManager : IRequestRouting
    {
        /// <summary>
        /// Determine the required history access permission depending on the HistoryUpdateDetails
        /// </summary>
        /// <param name="historyUpdateDetails">The HistoryUpdateDetails passed in</param>
        /// <returns>The corresponding history access permission</returns>
        protected internal static PermissionType DetermineHistoryAccessPermission(
            HistoryUpdateDetails historyUpdateDetails)
        {
            return NodeManagerRequestValidation.DetermineHistoryAccessPermission(historyUpdateDetails);
        }

        /// <summary>
        ///  Determine the History PermissionType depending on PerformUpdateType
        /// </summary>
        /// <returns>The corresponding PermissionType</returns>
        protected static PermissionType GetHistoryPermissionType(PerformUpdateType updateType)
        {
            return NodeManagerRequestValidation.GetHistoryPermissionType(updateType);
        }

        /// <inheritdoc/>
        RequestExecutionState.RoutingScope IRequestRouting.CaptureRequest(OperationContext context)
        {
            return m_serviceDispatch.CaptureRouting(context);
        }

        /// <inheritdoc/>
        void IRequestRouting.PinRequest(OperationContext context)
        {
            // These services recapture routing after their mutation-admission wait.
            if (context.RequestType is RequestType.AddNodes or
                RequestType.DeleteNodes or
                RequestType.AddReferences or
                RequestType.DeleteReferences)
            {
                return;
            }
            context.Execution.PinRouting(m_nodeManagers);
        }

        /// <inheritdoc/>
        ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> IRequestRouting.GetManagerHandleAsync(
            OperationContext context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            return m_serviceDispatch.GetManagerHandleAsync(context, nodeId, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask<(NodeHandle? Handle, IAsyncNodeManager? NodeManager, NodeState? Node)> IRequestRouting.ResolveNodeAsync(
            OperationContext context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            return m_serviceDispatch.ResolveNodeForValidationAsync(context, nodeId, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask<NodeState?> IRequestRouting.FindNodeInAddressSpaceAsync(
            OperationContext context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            return m_serviceDispatch.FindNodeInAddressSpaceAsync(context, nodeId, cancellationToken);
        }

        /// <summary>
        /// Resolves a node's handle and owning node manager on live routing, through the custom lookup
        /// installed with <see cref="SetHandleLookup"/> when there is one.
        /// </summary>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> IMasterNodeManager.GetManagerHandleAsync(
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            return m_serviceDispatch.GetLiveManagerHandleAsync(nodeId, cancellationToken);
        }

        /// <summary>
        /// Installs or removes the custom handle lookup that service dispatch consults before the
        /// namespace routing table.
        /// </summary>
        /// <remarks>
        /// This is the explicit opt-in for custom handle resolution: service dispatch never detects a
        /// lookup by inspecting the type of the master node manager. Install the lookup before the server
        /// starts; requests already being dispatched may still use the previous lookup.
        /// A custom lookup prevents retained-node admission because its ownership cannot be proven.
        /// </remarks>
        /// <param name="lookup">The lookup, or <c>null</c> to resolve through the routing table only.</param>
        /// <exception cref="ServiceResultException">
        /// A custom lookup would invalidate outstanding retained-node dependencies.
        /// </exception>
        public void SetHandleLookup(INodeManagerHandleLookup? lookup)
        {
            m_serviceDispatch.SetHandleLookup(lookup);
        }

        /// <summary>
        /// Resolves a node's handle and owning node manager through the namespace routing table only,
        /// without the custom lookup installed with <see cref="SetHandleLookup"/>.
        /// </summary>
        /// <remarks>
        /// A custom <see cref="INodeManagerHandleLookup"/> falls back to this method for the nodes it does
        /// not handle. With an operation context it resolves through the routing image the operation pinned
        /// and the readiness it carries; a null context resolves on live routing.
        /// </remarks>
        /// <param name="context">The operation selecting routes, or null for live routing.</param>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        public ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> ResolveManagerHandleAsync(
            OperationContext? context,
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ResolveManagerHandleCoreAsync(context, nodeId, cancellationToken);
        }

        /// <summary>
        /// Resolves a node's handle and owning node manager through the namespace routing table only.
        /// </summary>
        /// <remarks>
        /// Overriding this method no longer changes service dispatch. Implement
        /// <see cref="INodeManagerHandleLookup"/> and install it with <see cref="SetHandleLookup"/>.
        /// </remarks>
        /// <param name="context">The operation selecting routes, or null for live routing.</param>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        [Obsolete("Overriding this method no longer changes service dispatch. Implement INodeManagerHandleLookup " +
            "and install it with SetHandleLookup; call ResolveManagerHandleAsync for routing-table resolution.")]
        public virtual ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> GetManagerHandleAsync(
            OperationContext? context,
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            return ResolveManagerHandleAsync(context, nodeId, cancellationToken);
        }

        /// <summary>
        /// Performs a context-free lookup through the custom lookup, if any, on live routing.
        /// </summary>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        private ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> LookupManagerHandleAsync(
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            // Honors a reimplementation of the interface lookup.
            return ((IMasterNodeManager)this).GetManagerHandleAsync(nodeId, cancellationToken);
        }

        /// <summary>
        /// Checks whether a node is currently published by any NodeManager.
        /// </summary>
        /// <remarks>
        /// The query reads the live routing, so a caller inside a dispatched service call, such as a method
        /// callback that has just published a NodeManager, sees what was committed after the call captured its
        /// routing image. The result is a live published-existence answer only. It is not a retained captured
        /// service handle: the handle resolved by the lookup is discarded and the answer must not be used to
        /// perform later service operations. The lookup goes through
        /// <see cref="IMasterNodeManager.GetManagerHandleAsync"/> exactly once.
        /// </remarks>
        /// <param name="nodeId">The node to look up.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>True if a NodeManager resolves a handle for the node.</returns>
        public async ValueTask<bool> IsNodeMaterializedAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            (NodeHandle? handle, IAsyncNodeManager? _) = await LookupManagerHandleAsync(nodeId, cancellationToken)
                .ConfigureAwait(false);
            return handle is not null;
        }

        /// <summary>
        /// Registers a set of node ids.
        /// </summary>
        /// <remarks>
        /// The default master node manager returns the requested node ids unchanged, so registered-node
        /// results remain stable across replicas without additional mirroring.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="nodesToRegister"/> is <c>null</c>.</exception>
        public virtual void RegisterNodes(
            OperationContext context,
            ArrayOf<NodeId> nodesToRegister,
            out ArrayOf<NodeId> registeredNodeIds)
        {
            // return the node id provided.
            registeredNodeIds = nodesToRegister;

            m_logger.MasterNodeManagerRegisterNodesCountCount(nodesToRegister.Count);

            // it is up to the node managers to assign the handles.
            /*
            List<bool> processedNodes = new List<bool>(new bool[itemsToDelete.Count]);

            for (int ii = 0; ii < m_nodeManagers.Count; ii++)
            {
                m_nodeManagers[ii].RegisterNodes(
                    context,
                    nodesToRegister,
                    registeredNodeIds,
                    processedNodes);
            }
            */
        }

        /// <inheritdoc/>
        public virtual void UnregisterNodes(
            OperationContext context,
            ArrayOf<NodeId> nodesToUnregister)
        {
            m_logger.MasterNodeManagerUnregisterNodesCountCount(nodesToUnregister.Count);

            // it is up to the node managers to assign the handles.
            /*
            List<bool> processedNodes = new List<bool>(new bool[itemsToDelete.Count]);

            for (int ii = 0; ii < m_nodeManagers.Count; ii++)
            {
                m_nodeManagers[ii].RegisterNodes(
                    context,
                    nodesToUnregister,
                    processedNodes);
            }
            */
        }

        /// <inheritdoc/>
        public virtual ValueTask<(ArrayOf<BrowsePathResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            TranslateBrowsePathsToNodeIdsAsync(
            OperationContext context,
            ArrayOf<BrowsePath> browsePaths,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.TranslateBrowsePathsToNodeIdsAsync(
                context,
                browsePaths,
                cancellationToken);
        }

        /// <summary>
        /// Updates the diagnostics return parameter.
        /// </summary>
        protected void UpdateDiagnostics(
            OperationContext context,
            bool diagnosticsExist,
            ref List<DiagnosticInfo> diagnosticInfos)
        {
            m_serviceDispatch.UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);
        }

        /// <summary>
        /// Translates a browse path.
        /// </summary>
        protected ValueTask<ServiceResult> TranslateBrowsePathAsync(
            OperationContext context,
            BrowsePath browsePath,
            BrowsePathResult result,
            CancellationToken cancellationToken)
        {
            return m_serviceDispatch.TranslateBrowsePathAsync(context, browsePath, result, cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask<(ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> BrowseAsync(
            OperationContext context,
            ViewDescription view,
            uint maxReferencesPerNode,
            ArrayOf<BrowseDescription> nodesToBrowse,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.BrowseAsync(
                context,
                view,
                maxReferencesPerNode,
                nodesToBrowse,
                cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask<(ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            BrowseNextAsync(
                OperationContext context,
                bool releaseContinuationPoints,
                ArrayOf<ByteString> continuationPoints,
                CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.BrowseNextAsync(
                context,
                releaseContinuationPoints,
                continuationPoints,
                cancellationToken);
        }

        /// <summary>
        /// Returns the set of references that meet the filter criteria.
        /// </summary>
        protected ValueTask<ServiceResult> BrowseAsync(
            OperationContext context,
            ViewDescription? view,
            uint maxReferencesPerNode,
            bool assignContinuationPoint,
            BrowseDescription nodeToBrowse,
            BrowseResult result,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.BrowseAsync(
                context,
                view,
                maxReferencesPerNode,
                assignContinuationPoint,
                nodeToBrowse,
                result,
                cancellationToken);
        }

        /// <summary>
        /// Loops until browse is complete for max results reached.
        /// </summary>
        protected ValueTask<(
            ServiceResult serviceResult,
            ContinuationPoint? cp,
            ArrayOf<ReferenceDescription> references
            )> FetchReferencesAsync(
                OperationContext context,
                bool assignContinuationPoint,
                ContinuationPoint cp,
                ArrayOf<ReferenceDescription> references,
                CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.FetchReferencesAsync(
                context,
                assignContinuationPoint,
                cp,
                references,
                cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<NodeState?> FindNodeInAddressSpaceAsync(NodeId nodeId, CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.FindNodeInAddressSpaceAsync(nodeId, cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)> ReadAsync(
            OperationContext context,
            double maxAge,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<ReadValueId> nodesToRead,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ReadAsync(
                context,
                maxAge,
                timestampsToReturn,
                nodesToRead,
                cancellationToken);
        }

        /// <summary>
        /// Whether a Read service call may read through <see cref="ReadPooledAsync"/>:
        /// only when <see cref="ReadAsync"/> is neither overridden nor reimplemented for
        /// <see cref="IMasterNodeManager"/>, because either may keep the results it got from the base
        /// implementation.
        /// </summary>
        internal bool PoolsReadResults
        {
            get
            {
                int state = Volatile.Read(ref m_poolsReadResults);
                if (state == 0)
                {
                    Func<OperationContext, double, TimestampsToReturn, ArrayOf<ReadValueId>, CancellationToken,
                        ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)>> read = ReadAsync;
                    Func<OperationContext, double, TimestampsToReturn, ArrayOf<ReadValueId>, CancellationToken,
                        ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)>> dispatched =
                            ((IMasterNodeManager)this).ReadAsync;
                    state = IsOverridden(read, dispatched) ? 2 : 1;
                    Volatile.Write(ref m_poolsReadResults, state);
                }
                return state == 1;
            }
        }

        /// <summary>
        /// Reads like <see cref="ReadAsync"/> into <paramref name="buffer"/>, a rented buffer
        /// of one entry per node to read. The buffer is returned when the read fails;
        /// otherwise the caller owns it with the result values and returns it once the
        /// response that carries them was sent.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)> ReadPooledAsync(
            OperationContext context,
            double maxAge,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<ReadValueId> nodesToRead,
            ReadResultBuffer buffer,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ReadPooledAsync(
                context,
                maxAge,
                timestampsToReturn,
                nodesToRead,
                buffer,
                cancellationToken);
        }

        /// <summary>
        /// Whether ActivateSession may notify the node managers through
        /// <see cref="NotifyRegisteredSessionActivatedAsync"/>: only when <see cref="SessionActivatedAsync"/> is
        /// neither overridden nor reimplemented for <see cref="IMasterNodeManager"/>, so such an implementation
        /// still sees every activation.
        /// </summary>
        internal bool NotifiesRegisteredSessions
        {
            get
            {
                int state = Volatile.Read(ref m_notifiesRegisteredSessions);
                if (state == 0)
                {
                    Func<OperationContext, NodeId, CancellationToken, ValueTask> activated = SessionActivatedAsync;
                    Func<OperationContext, NodeId, CancellationToken, ValueTask> dispatched =
                        ((IMasterNodeManager)this).SessionActivatedAsync;
                    state = IsOverridden(activated, dispatched) ? 2 : 1;
                    Volatile.Write(ref m_notifiesRegisteredSessions, state);
                }
                return state == 1;
            }
        }

        /// <summary>
        /// Whether one of this class's virtual methods is overridden or reimplemented. A delegate to a virtual
        /// method binds the most derived override, which is declared on another type than the method's base
        /// definition; a delegate through <see cref="IMasterNodeManager"/> binds the method the interface
        /// dispatches to, which differs when a subclass reimplements the interface member. When the methods
        /// cannot be inspected, the method is treated as overridden.
        /// </summary>
        private static bool IsOverridden(Delegate viaClass, Delegate viaInterface)
        {
            try
            {
                MethodInfo bound = viaClass.Method;
                return bound.DeclaringType != bound.GetBaseDefinition().DeclaringType ||
                    !viaInterface.Method.Equals(bound);
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>
        /// 0 = not determined, 1 = pooled, 2 = overridden.
        /// </summary>
        private int m_poolsReadResults;

        /// <summary>
        /// 0 = not determined, 1 = notifies registered sessions, 2 = overridden.
        /// </summary>
        private int m_notifiesRegisteredSessions;

        /// <inheritdoc/>
        public virtual ValueTask<(ArrayOf<HistoryReadResult> values, ArrayOf<DiagnosticInfo> diagnosticInfos)> HistoryReadAsync(
            OperationContext context,
            ExtensionObject historyReadDetails,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ArrayOf<HistoryReadValueId> nodesToRead,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.HistoryReadAsync(
                context,
                historyReadDetails,
                timestampsToReturn,
                releaseContinuationPoints,
                nodesToRead,
                cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> WriteAsync(
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.WriteAsync(context, nodesToWrite, cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask<(ArrayOf<HistoryUpdateResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            HistoryUpdateAsync(
                OperationContext context,
                ArrayOf<ExtensionObject> historyUpdateDetails,
                CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.HistoryUpdateAsync(context, historyUpdateDetails, cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask<(ArrayOf<CallMethodResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            CallAsync(
                OperationContext context,
                ArrayOf<CallMethodRequest> methodsToCall,
                CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.CallAsync(context, methodsToCall, cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ConditionRefreshAsync(context, monitoredItems, cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask CreateMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterResults,
            IList<IMonitoredItem> monitoredItems,
            bool createDurable,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.CreateMonitoredItemsAsync(
                context,
                subscriptionId,
                publishingInterval,
                timestampsToReturn,
                itemsToCreate,
                errors,
                filterResults,
                monitoredItems,
                createDurable,
                cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask RestoreMonitoredItemsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.RestoreMonitoredItemsAsync(
                itemsToRestore,
                monitoredItems,
                savedOwnerIdentity,
                cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            IList<IMonitoredItem> monitoredItems,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterResults,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ModifyMonitoredItemsAsync(
                context,
                timestampsToReturn,
                monitoredItems,
                itemsToModify,
                errors,
                filterResults,
                cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            IList<IMonitoredItem> monitoredItems,
            IList<ServiceResult> errors,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.TransferMonitoredItemsAsync(
                context,
                sendInitialValues,
                monitoredItems,
                errors,
                transferOptions,
                cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            IList<IMonitoredItem> itemsToDelete,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.DeleteMonitoredItemsAsync(
                context,
                subscriptionId,
                itemsToDelete,
                errors,
                cancellationToken);
        }

        /// <inheritdoc/>
        public virtual ValueTask SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            IList<IMonitoredItem> itemsToModify,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.SetMonitoringModeAsync(
                context,
                monitoringMode,
                itemsToModify,
                errors,
                cancellationToken);
        }

        /// <summary>
        /// The maximum number of continuation points per Browse request, as configured; 0 means no limit.
        /// </summary>
        internal uint MaxContinuationPointsPerBrowse => m_maxContinuationPointsPerBrowse;

        /// <summary>
        /// Validates a monitoring attributes parameter.
        /// </summary>
        protected internal static ServiceResult? ValidateMonitoringAttributes(MonitoringParameters attributes)
        {
            return NodeManagerRequestValidation.ValidateMonitoringAttributes(attributes);
        }

        /// <summary>
        /// Validates a monitoring filter.
        /// </summary>
        protected internal static ServiceResult? ValidateMonitoringFilter(ExtensionObject filter)
        {
            return NodeManagerRequestValidation.ValidateMonitoringFilter(filter);
        }

        /// <summary>
        /// Validates a monitored item create request parameter.
        /// </summary>
        protected ValueTask<ServiceResult?> ValidateMonitoredItemCreateRequestAsync(
            OperationContext operationContext,
            MonitoredItemCreateRequest item,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ValidateMonitoredItemCreateRequestAsync(
                operationContext,
                item,
                cancellationToken);
        }

        /// <summary>
        /// Validates a monitored item modify request parameter.
        /// </summary>
        protected internal static ServiceResult? ValidateMonitoredItemModifyRequest(
            MonitoredItemModifyRequest item)
        {
            return NodeManagerRequestValidation.ValidateMonitoredItemModifyRequest(item);
        }

        /// <summary>
        /// Validates a call request item parameter and checks access rights and role permissions.
        /// </summary>
        protected ValueTask<ServiceResult> ValidateCallRequestItemAsync(
            OperationContext operationContext,
            CallMethodRequest callMethodRequest,
            Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ValidateCallRequestItemAsync(
                operationContext,
                callMethodRequest,
                uniqueNodesReadAttributes,
                permissionsOnly,
                cancellationToken);
        }

        /// <summary>
        /// Validates a Read or MonitoredItemCreate request. It validates also access rights and role permissions
        /// </summary>
        protected ValueTask<ServiceResult?> ValidateReadRequestAsync(
            OperationContext operationContext,
            ReadValueId readValueId,
            Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ValidateReadRequestAsync(
                operationContext,
                readValueId,
                uniqueNodesReadAttributes,
                permissionsOnly,
                cancellationToken);
        }

        /// <summary>
        /// Validates a Write request. It validates also access rights and role permissions
        /// </summary>
        protected ValueTask<ServiceResult?> ValidateWriteRequestAsync(
            OperationContext operationContext,
            WriteValue writeValue,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ValidateWriteRequestAsync(
                operationContext,
                writeValue,
                uniqueNodesServiceAttributes,
                permissionsOnly,
                cancellationToken);
        }

        /// <summary>
        /// Validates a HistoryRead request. It validates also access rights and role permissions
        /// </summary>
        protected ValueTask<ServiceResult?> ValidateHistoryReadRequestAsync(
            OperationContext operationContext,
            HistoryReadValueId historyReadValueId,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ValidateHistoryReadRequestAsync(
                operationContext,
                historyReadValueId,
                cancellationToken);
        }

        /// <summary>
        ///  Validates a HistoryUpdate request. It validates also access rights and role permissions
        /// </summary>
        protected ValueTask<ServiceResult?> ValidateHistoryUpdateRequestAsync(
            OperationContext operationContext,
            HistoryUpdateDetails historyUpdateDetails,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ValidateHistoryUpdateRequestAsync(
                operationContext,
                historyUpdateDetails,
                cancellationToken);
        }

        /// <summary>
        /// Check if the Base NodeClass attributes and NameSpace meta-data attributes
        /// are valid for the given operation context of the specified node.
        /// </summary>
        /// <param name="context">The Operation Context</param>
        /// <param name="nodeId">The node whose attributes are validated</param>
        /// <param name="requestedPermision">The requested permission</param>
        /// <param name="uniqueNodesServiceAttributes">The cache holding the values of the attributes neeeded to be used in subsequent calls</param>
        /// <param name="permissionsOnly">Only the AccessRestrictions and RolePermission attributes are read. Should be false if uniqueNodesServiceAttributes is not null</param>
        /// <param name="cancellationToken">The Cancellation Token</param>
        /// <returns>StatusCode Good if permission is granted, BadUserAccessDenied if not granted
        /// or a bad status code describing the validation process failure </returns>
        protected ValueTask<ServiceResult> ValidatePermissionsAsync(
            OperationContext context,
            NodeId nodeId,
            PermissionType requestedPermision,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ValidatePermissionsAsync(
                context,
                nodeId,
                requestedPermision,
                uniqueNodesServiceAttributes,
                permissionsOnly,
                cancellationToken);
        }

        /// <summary>
        /// Check if the Base NodeClass attributes and NameSpace meta-data attributes
        /// are valid for the given operation context of the specified node.
        /// </summary>
        /// <param name="context">The Operation Context</param>
        /// <param name="nodeManager">The node manager handling the nodeHandle</param>
        /// <param name="nodeHandle">The node handle of the node whose attributes are validated</param>
        /// <param name="requestedPermision">The requested permission</param>
        /// <param name="uniqueNodesServiceAttributes">The cache holding the values of the attributes neeeded to be used in subsequent calls</param>
        /// <param name="permissionsOnly">Only the AccessRestrictions and RolePermission attributes are read. Should be false if uniqueNodesServiceAttributes is not null</param>
        /// <param name="cancellationToken">The Cancellation Token</param>
        /// <returns>StatusCode Good if permission is granted, BadUserAccessDenied if not granted
        /// or a bad status code describing the validation process failure </returns>
        protected ValueTask<ServiceResult> ValidatePermissionsAsync(
            OperationContext context,
            IAsyncNodeManager? nodeManager,
            NodeHandle? nodeHandle,
            PermissionType requestedPermision,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            return m_serviceDispatch.ValidatePermissionsAsync(
                context,
                nodeManager,
                nodeHandle,
                requestedPermision,
                uniqueNodesServiceAttributes,
                permissionsOnly,
                cancellationToken);
        }

        /// <summary>
        /// Validate the AccessRestrictions attribute
        /// </summary>
        /// <param name="context">The Operation Context</param>
        /// <param name="nodeMetadata">Metadata</param>
        /// <returns>Good if the AccessRestrictions passes the validation</returns>
        /// <remarks>
        /// The type hierarchy exemption is applied as for a visibility (Browse/Read)
        /// request. Use the overload taking the requested permission to enforce the
        /// restrictions on type nodes for any other operation.
        /// </remarks>
        protected internal static ServiceResult ValidateAccessRestrictions(
            OperationContext context,
            NodeMetadata nodeMetadata)
        {
            return NodeManagerRequestValidation.ValidateAccessRestrictions(context, nodeMetadata);
        }

        /// <summary>
        /// Validate the AccessRestrictions attribute for the requested permission.
        /// </summary>
        /// <param name="context">The Operation Context</param>
        /// <param name="nodeMetadata">Metadata</param>
        /// <param name="requestedPermission">The permission the operation requires.</param>
        /// <returns>Good if the AccessRestrictions passes the validation</returns>
        protected internal static ServiceResult ValidateAccessRestrictions(
            OperationContext context,
            NodeMetadata nodeMetadata,
            PermissionType requestedPermission)
        {
            return NodeManagerRequestValidation.ValidateAccessRestrictions(context, nodeMetadata, requestedPermission);
        }

        /// <summary>
        /// Validates the role permissions without the role permissions the server applies to
        /// namespaces that configure none (<see cref="StandardServer.NamespaceDefaultRolePermissions"/>),
        /// which only the server's own permission checks can supply.
        /// </summary>
        /// <remarks>
        /// <c>null</c> metadata imposes no restriction and returns Good. Callers that
        /// must fail closed check for missing metadata themselves.
        /// </remarks>
        protected internal static ServiceResult ValidateRolePermissions(
            OperationContext context,
            NodeMetadata? nodeMetadata,
            PermissionType requestedPermission,
            ILogger? logger = null)
        {
            return NodeManagerRequestValidation.ValidateRolePermissions(
                null, context, nodeMetadata, requestedPermission, logger);
        }

        ValueTask<IMonitoredItemTransferTransaction>
            IMonitoredItemTransferCoordinator.PrepareMonitoredItemsTransferAsync(
                OperationContext destinationContext,
                bool sendInitialValues,
                IList<IMonitoredItem> monitoredItems,
                IList<ServiceResult> errors,
                MonitoredItemTransferOptions transferOptions,
                CancellationToken cancellationToken)
        {
            return m_serviceDispatch.PrepareMonitoredItemsTransferAsync(
                destinationContext,
                sendInitialValues,
                monitoredItems,
                errors,
                transferOptions,
                cancellationToken);
        }

        private readonly uint m_maxContinuationPointsPerBrowse;
        private readonly NodeManagerServiceDispatcher m_serviceDispatch;
    }
}
