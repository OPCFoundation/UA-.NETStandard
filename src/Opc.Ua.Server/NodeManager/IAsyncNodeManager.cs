// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The "Call" service of a node manager.
    /// </summary>
    public interface ICallAsyncNodeManager
    {
        /// <summary>
        /// Calls the methods of the operations the dispatcher routed to this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every operation passed is owned by this node manager: the dispatcher routed it by
        /// the <see cref="CallMethodRequest.ObjectId"/> before calling any node manager, and
        /// <see cref="CallOperation.Handle"/> is the handle the routing resolved. Node
        /// managers never see the operations of other node managers. For a client request
        /// the dispatcher has already checked the Call permission on the object and on the
        /// method.
        /// </para>
        /// <para>
        /// The node manager sets a result or an error for every operation; an operation it
        /// leaves alone is answered with <see cref="StatusCodes.BadNodeIdUnknown"/>.
        /// </para>
        /// <para>
        /// The dispatcher may call other node managers for the same request concurrently,
        /// but never this node manager twice for one request. The operations are a view of
        /// the request that is valid until the returned task completes; read
        /// <c>operations.Span[i]</c> again after an await (a span cannot cross an await,
        /// the operation struct can).
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="operations">The operations owned by this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask CallAsync(
            OperationContext context,
            ReadOnlyMemory<CallOperation> operations,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The "Read" service of a node manager.
    /// </summary>
    public interface IReadAsyncNodeManager
    {
        /// <summary>
        /// Reads the attributes of the operations the dispatcher routed to this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every operation passed is owned by this node manager: the dispatcher routed it by
        /// its NodeId before calling any node manager, and <see cref="ReadOperation.Handle"/>
        /// is the handle the routing resolved. Node managers never see the operations of
        /// other node managers. For a client request the dispatcher has already validated
        /// the request (known attribute, valid index range, no data encoding or index range
        /// for attributes other than Value) and checked the permissions of the node.
        /// </para>
        /// <para>
        /// The node manager sets a value and an error for every operation; an operation it
        /// leaves alone is answered with <see cref="StatusCodes.BadNodeIdUnknown"/>. The
        /// dispatcher copies the error into the status of the value, creates a value for a
        /// bad error without one, and removes the timestamps the client does not want.
        /// </para>
        /// <para>
        /// The dispatcher charges the values against the response byte budget of the request
        /// after every node manager returned. A node manager may stop reading once its own
        /// values exceed the bytes the budget has left; the request then fails with
        /// <see cref="StatusCodes.BadResponseTooLarge"/>.
        /// </para>
        /// <para>
        /// The dispatcher may call other node managers for the same request concurrently,
        /// but never this node manager twice for one request. The operations are a view of
        /// the request that is valid until the returned task completes; read
        /// <c>operations.Span[i]</c> again after an await (a span cannot cross an await,
        /// the operation struct can).
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="maxAge">The maximum age of the values.</param>
        /// <param name="operations">The operations owned by this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The "Write" service of a node manager.
    /// </summary>
    public interface IWriteAsyncNodeManager
    {
        /// <summary>
        /// Writes the values of the operations the dispatcher routed to this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every operation passed is owned by this node manager: the dispatcher routed it by
        /// its NodeId before calling any node manager, and <see cref="WriteOperation.Handle"/>
        /// is the handle the routing resolved. Node managers never see the operations of
        /// other node managers. For a client request the dispatcher has already validated
        /// the request and checked the permissions of the node.
        /// </para>
        /// <para>
        /// The node manager sets an error for every operation; an operation it leaves alone
        /// is answered with <see cref="StatusCodes.BadNodeIdUnknown"/> and audited by the
        /// dispatcher.
        /// </para>
        /// <para>
        /// The dispatcher may call other node managers for the same request concurrently,
        /// but never this node manager twice for one request. The operations are a view of
        /// the request that is valid until the returned task completes; read
        /// <c>operations.Span[i]</c> again after an await (a span cannot cross an await,
        /// the operation struct can).
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="operations">The operations owned by this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask WriteAsync(
            OperationContext context,
            ReadOnlyMemory<WriteOperation> operations,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The "HistoryRead" service of a node manager.
    /// </summary>
    public interface IHistoryReadAsyncNodeManager
    {
        /// <summary>
        /// Reads the history of the operations the dispatcher routed to this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every operation passed is owned by this node manager: the dispatcher routed it by
        /// its NodeId before calling any node manager, and
        /// <see cref="HistoryReadOperation.Handle"/> is the handle the routing resolved.
        /// Node managers never see the operations of other node managers. For a client
        /// request the dispatcher has already checked the ReadHistory permission of the
        /// node. Operations that resume a continuation point are dispatched one at a time
        /// to the node manager that issued the continuation point.
        /// </para>
        /// <para>
        /// The node manager sets a result or an error for every operation; an operation it
        /// leaves alone is answered with <see cref="StatusCodes.BadNodeIdUnknown"/>.
        /// </para>
        /// <para>
        /// The dispatcher may call other node managers for the same request concurrently,
        /// but never this node manager twice for one request. The operations are a view of
        /// the request that is valid until the returned task completes; read
        /// <c>operations.Span[i]</c> again after an await (a span cannot cross an await,
        /// the operation struct can).
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="details">The details of the history read.</param>
        /// <param name="timestampsToReturn">The timestamps to return.</param>
        /// <param name="releaseContinuationPoints">Whether to release continuation points only.</param>
        /// <param name="operations">The operations owned by this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask HistoryReadAsync(
            OperationContext context,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ReadOnlyMemory<HistoryReadOperation> operations,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The "HistoryUpdate" service of a node manager.
    /// </summary>
    public interface IHistoryUpdateAsyncNodeManager
    {
        /// <summary>
        /// Updates the history of the operations the dispatcher routed to this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every operation passed is owned by this node manager and has details of
        /// <paramref name="detailsType"/>: the dispatcher routed it by
        /// <see cref="HistoryUpdateDetails.NodeId"/> before calling any node manager, and
        /// <see cref="HistoryUpdateOperation.Handle"/> is the handle the routing resolved.
        /// Node managers never see the operations of other node managers. For a client
        /// request the dispatcher has already checked the permission the update requires.
        /// </para>
        /// <para>
        /// The node manager sets a result or an error for every operation; an operation it
        /// leaves alone is answered with <see cref="StatusCodes.BadNodeIdUnknown"/>.
        /// </para>
        /// <para>
        /// The dispatcher may call other node managers for the same request concurrently,
        /// but never this node manager twice for one request. The operations are a view of
        /// the request that is valid until the returned task completes; read
        /// <c>operations.Span[i]</c> again after an await (a span cannot cross an await,
        /// the operation struct can).
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="detailsType">The type of the details of the operations.</param>
        /// <param name="operations">The operations owned by this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask HistoryUpdateAsync(
            OperationContext context,
            Type detailsType,
            ReadOnlyMemory<HistoryUpdateOperation> operations,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The "ConditionRefresh" method of a node manager.
    /// </summary>
    public interface IConditionRefreshAsyncNodeManager
    {
        /// <summary>
        /// Tells the NodeManager to refresh any conditions.
        /// </summary>
        /// <remarks>
        /// A broadcast: every node manager is called with the event monitored items of the
        /// subscription, which the master node manager owns.
        /// </remarks>
        ValueTask<ServiceResult> ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Asynchronous handling of the TranslateBrowsePath service operation.
    /// </summary>
    public interface ITranslateBrowsePathAsyncNodeManager
    {
        /// <summary>
        /// Finds the targets of the relative path from the source node.
        /// </summary>
        /// <param name="context">The context to used when processing the request.</param>
        /// <param name="sourceHandle">The handle for the source node.</param>
        /// <param name="relativePath">The relative path to follow.</param>
        /// <param name="targetIds">The NodeIds for any target at the end of the relative path.</param>
        /// <param name="unresolvedTargetIds">The NodeIds for any local target that is in another NodeManager.</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <remarks>
        /// Called per source node: the dispatcher resolves the source handle first.
        /// A null context indicates that the server's internal logic is making the call.
        /// The first target in the list must be the target that matches the instance declaration (if applicable).
        /// Any local targets that belong to other NodeManagers are returned as unresolvedTargetIds.
        /// The caller must check the BrowseName to determine if it matches the relativePath.
        /// The implementor must not throw an exception if the source or target nodes do not exist.
        /// </remarks>
        /// <exception cref="ArgumentNullException">Thrown if the sourceHandle, relativePath or targetIds parameters are null.</exception>
        ValueTask TranslateBrowsePathAsync(
            OperationContext context,
            NodeHandle sourceHandle,
            RelativePathElement relativePath,
            IList<ExpandedNodeId> targetIds,
            IList<NodeId> unresolvedTargetIds,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Asynchronous handling of the Browse service operation.
    /// </summary>
    public interface IBrowseAsyncNodeManager
    {
        /// <summary>
        /// Returns the set of references that meet the filter criteria.
        /// </summary>
        /// <param name="context">The context to used when processing the request.</param>
        /// <param name="continuationPoint">The continuation point that stores the state of the Browse operation.</param>
        /// <param name="references">The list of references that meet the filter criteria.</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <remarks>
        /// Called per node to browse: the dispatcher resolves the handle of the node first.
        /// NodeManagers will likely have references to other NodeManagers which means they will not be able
        /// to apply the NodeClassMask or fill in the attributes for the target Node. In these cases the
        /// NodeManager must return a ReferenceDescription with the NodeId and ReferenceTypeId set. The caller will
        /// be responsible for filling in the target attributes.
        /// The references parameter may already contain references when the method is called. The implementer must
        /// include these references when calculating whether a continuation point must be returned.
        /// Dispose a consumed or replaced continuation point before returning null or its replacement.
        /// On failure, leave disposal to the dispatcher. On successful paging, the dispatcher transfers ownership
        /// to the session's continuation-point store.
        /// </remarks>
        /// <returns>The continuation point that stores the state of the Browse operation or null if there are no more references to return.</returns>
        /// <exception cref="ArgumentNullException">Thrown if the context, continuationPoint or references parameters are null.</exception>
        /// <exception cref="ServiceResultException">Thrown if an error occurs during processing.</exception>
        ValueTask<ContinuationPoint?> BrowseAsync(
            OperationContext context,
            ContinuationPoint continuationPoint,
            IList<ReferenceDescription> references,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The "SetMonitoringMode" service of a node manager.
    /// </summary>
    public interface ISetMonitoringModeAsyncNodeManager
    {
        /// <summary>
        /// Changes the monitoring mode of the data monitored items bound to this node manager.
        /// </summary>
        /// <remarks>
        /// Every operation passed is a data monitored item bound to this node manager; node
        /// managers never see the items of other node managers. The node manager sets an
        /// error for every operation; an operation it leaves alone is answered with
        /// <see cref="StatusCodes.BadMonitoredItemIdInvalid"/>. The dispatcher may call other
        /// node managers for the same request concurrently, but never this node manager twice
        /// for one request.
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="monitoringMode">The monitoring mode to set.</param>
        /// <param name="operations">The operations owned by this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The monitored-item transfer of a node manager.
    /// </summary>
    public interface ITransferMonitoredItemsAsyncNodeManager
    {
        /// <summary>
        /// Transfers the data monitored items bound to this node manager.
        /// </summary>
        /// <remarks>
        /// Every operation passed is a data monitored item bound to this node manager; node
        /// managers never see the items of other node managers. The node manager sets an
        /// error for every operation; an operation it leaves alone is answered with
        /// <see cref="StatusCodes.BadMonitoredItemIdInvalid"/>. Queue initial values from
        /// monitored items in the node managers unless <paramref name="transferOptions"/>
        /// requests deferred initial values. The dispatcher may call other node managers for
        /// the same request concurrently, but never this node manager twice for one request.
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="sendInitialValues">Whether the subscription sends initial values.</param>
        /// <param name="operations">The operations owned by this node manager.</param>
        /// <param name="transferOptions">Options that describe the transfer execution.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Describes how a monitored-item transfer callback is being executed.
    /// </summary>
    public sealed class MonitoredItemTransferOptions
    {
        /// <summary>
        /// Gets or sets a value indicating whether node managers shall defer
        /// calls to <see cref="IMonitoredItem.SetupResendDataTrigger"/> until
        /// the owning subscription commits the transfer.
        /// </summary>
        public bool DeferInitialValues { get; set; }

        /// <summary>
        /// What to run once the subscription belongs to its new session. Node managers add to it
        /// concurrently. Without it, the caller does not tell when the transfer is committed.
        /// </summary>
        internal ConcurrentQueue<Func<CancellationToken, ValueTask>>? Committed { get; init; }

        /// <summary>
        /// Whether the caller of the server's transfer does not tell when it commits. What is in
        /// <see cref="Committed"/> then runs at the end of the call, when the monitored items can still
        /// belong to the old session.
        /// </summary>
        internal bool KeepsSession { get; init; }

        /// <summary>
        /// Runs what the node managers deferred until the transfer is committed.
        /// </summary>
        internal async ValueTask NotifyCommittedAsync(CancellationToken cancellationToken)
        {
            while (Committed != null && Committed.TryDequeue(out Func<CancellationToken, ValueTask>? notify))
            {
                await notify(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The "DeleteMonitoredItems" service of a node manager.
    /// </summary>
    public interface IDeleteMonitoredItemsAsyncNodeManager
    {
        /// <summary>
        /// Deletes the data monitored items bound to this node manager.
        /// </summary>
        /// <remarks>
        /// Every operation passed is a data monitored item bound to this node manager; node
        /// managers never see the items of other node managers. The node manager sets an
        /// error for every operation; an operation it leaves alone is answered with
        /// <see cref="StatusCodes.BadMonitoredItemIdInvalid"/>. The dispatcher may call other
        /// node managers for the same request concurrently, but never this node manager twice
        /// for one request.
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="operations">The operations owned by this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The "ModifyMonitoredItems" service of a node manager.
    /// </summary>
    public interface IModifyMonitoredItemsAsyncNodeManager
    {
        /// <summary>
        /// Modifies the data monitored items bound to this node manager.
        /// </summary>
        /// <remarks>
        /// Every operation passed is a data monitored item bound to this node manager, with
        /// a request that passed validation; node managers never see the items of other node
        /// managers. The node manager sets an error (and a filter result) for every
        /// operation; an operation it leaves alone is answered with
        /// <see cref="StatusCodes.BadMonitoredItemIdInvalid"/>. The dispatcher may call other
        /// node managers for the same request concurrently, but never this node manager twice
        /// for one request.
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="timestampsToReturn">The timestamps to return.</param>
        /// <param name="operations">The operations owned by this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The "CreateMonitoredItems" service of a node manager.
    /// </summary>
    public interface ICreateMonitoredItemsAsyncNodeManager
    {
        /// <summary>
        /// Creates the data monitored items the dispatcher routed to this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every operation passed is owned by this node manager: the dispatcher routed it by
        /// the NodeId of <see cref="MonitoredItemCreateRequest.ItemToMonitor"/> before calling
        /// any node manager, and <see cref="MonitoredItemCreateOperation.Handle"/> is the
        /// handle the routing resolved. Node managers never see the operations of other node
        /// managers, nor event monitored items, which the master node manager creates. For a
        /// client request the dispatcher has already validated the request and checked the
        /// permissions of the node.
        /// </para>
        /// <para>
        /// The node manager sets a monitored item or an error (and a filter result) for every
        /// operation; an operation it leaves alone is answered with
        /// <see cref="StatusCodes.BadNodeIdUnknown"/>.
        /// </para>
        /// <para>
        /// The dispatcher may call other node managers for the same request concurrently,
        /// but never this node manager twice for one request. The operations are a view of
        /// the request that is valid until the returned task completes; read
        /// <c>operations.Span[i]</c> again after an await (a span cannot cross an await,
        /// the operation struct can).
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="subscriptionId">The subscription of the monitored items.</param>
        /// <param name="publishingInterval">The publishing interval of the subscription.</param>
        /// <param name="timestampsToReturn">The timestamps to return.</param>
        /// <param name="operations">The operations owned by this node manager.</param>
        /// <param name="createDurable">Whether to create durable monitored items.</param>
        /// <param name="monitoredItemIdFactory">The factory of the monitored item ids.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask CreateMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemCreateOperation> operations,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Opt-in facet implemented by node managers that allow clients to
    /// add/delete nodes and add/delete references at runtime via the OPC UA
    /// NodeManagement service set (Part 4 §5.8).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Aggregated into the composite <see cref="IAsyncNodeManager"/> so every
    /// async node manager exposes the surface. <see cref="MasterNodeManager"/>
    /// short-circuits on <see cref="AllowNodeManagement"/> before invoking the
    /// per-item methods, so node managers that opt out incur no overhead.
    /// </para>
    /// <para>
    /// Node managers must set <see cref="AllowNodeManagement"/> to <c>true</c> to opt
    /// in. The default <see cref="AsyncCustomNodeManager"/> implementation returns
    /// <c>false</c>, so the service set returns <see cref="StatusCodes.BadUserAccessDenied"/>
    /// when targeting nodes owned by managers that have not opted in.
    /// </para>
    /// </remarks>
    public interface INodeManagementAsyncNodeManager
    {
        /// <summary>
        /// Indicates whether this node manager accepts NodeManagement service
        /// requests. When <c>false</c> the master dispatcher rejects per-item
        /// requests routed to this manager with <see cref="StatusCodes.BadUserAccessDenied"/>.
        /// </summary>
        bool AllowNodeManagement { get; }

        /// <summary>
        /// Adds a single node defined by <paramref name="item"/>. The implementation
        /// owns the target namespace identified by the requested NodeId, or by the
        /// BrowseName when the Server assigns the NodeId.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="item">The AddNodesItem to process.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A tuple containing the service result and the assigned NodeId
        /// (NodeId.Null on failure).</returns>
        ValueTask<(ServiceResult result, NodeId addedNodeId)> AddNodeAsync(
            OperationContext context,
            AddNodesItem item,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes a single node defined by <paramref name="item"/>. The implementation
        /// owns the node identified by <see cref="DeleteNodesItem.NodeId"/>.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="item">The DeleteNodesItem to process.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The service result. When <see cref="DeleteNodesItem.DeleteTargetReferences"/>
        /// is <c>true</c>, inverse references targeting the deleted node in other node
        /// managers are removed by the master dispatcher.</returns>
        ValueTask<ServiceResult> DeleteNodeAsync(
            OperationContext context,
            DeleteNodesItem item,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Adds a single reference whose source is owned by this node
        /// manager. The master dispatcher routes the complementary inverse edge
        /// to the target's owning node manager when the target is local.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="item">The AddReferencesItem describing the edge to add.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>
        /// <see cref="StatusCodes.Good"/> only when the edge was added, or
        /// <see cref="StatusCodes.BadDuplicateReferenceNotAllowed"/> when it already
        /// existed and was not changed. The existence check and addition must be atomic.
        /// Other results report a failure without claiming ownership of an edge.
        /// </returns>
        ValueTask<ServiceResult> AddReferenceAsync(
            OperationContext context,
            AddReferencesItem item,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes a single reference whose source is owned by this node manager.
        /// When <see cref="DeleteReferencesItem.DeleteBidirectional"/> is <c>true</c>
        /// the master dispatcher removes the complementary inverse edge from the
        /// target's owning node manager when the target is local.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="item">The DeleteReferencesItem describing the edge to remove.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        ValueTask<ServiceResult> DeleteReferenceAsync(
            OperationContext context,
            DeleteReferencesItem item,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// An interface to an object that creates a IAsyncNodeManager object.
    /// </summary>
    public interface IAsyncNodeManagerFactory
    {
        /// <summary>
        /// The IAsyncNodeManager factory.
        /// </summary>
        /// <param name="server">The context the host created for the node manager.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="cancellationToken">The cancellation token</param>
        ValueTask<IAsyncNodeManager> CreateAsync(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// The namespace table of the NodeManager.
        /// </summary>
        ArrayOf<string> NamespacesUris { get; }
    }

    /// <summary>
    /// A node manager that serves its part of the address space asynchronously.
    /// This interface is in active development and will be extended in future releases.
    /// Please use the sub interfaces to implement async support for specific service calls.
    /// </summary>
    public interface IAsyncNodeManager :
        ICallAsyncNodeManager,
        IReadAsyncNodeManager,
        IWriteAsyncNodeManager,
        IHistoryReadAsyncNodeManager,
        IHistoryUpdateAsyncNodeManager,
        IConditionRefreshAsyncNodeManager,
        ITranslateBrowsePathAsyncNodeManager,
        IBrowseAsyncNodeManager,
        ISetMonitoringModeAsyncNodeManager,
        ITransferMonitoredItemsAsyncNodeManager,
        IDeleteMonitoredItemsAsyncNodeManager,
        IModifyMonitoredItemsAsyncNodeManager,
        ICreateMonitoredItemsAsyncNodeManager,
        INodeManagementAsyncNodeManager,
        INodeIdFactory
    {
        /// <summary>
        /// Resolves the method a call executes on an object that was routed to this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The dispatcher calls this once per call, with the object it already resolved, before
        /// it checks permissions and passes the call to <c>CallAsync</c> as
        /// <see cref="CallOperation.Method"/>. Do not look the object up again.
        /// </para>
        /// <para>
        /// OPC 10000-4 §5.12.2: the object must be an Object or an ObjectType; throw a
        /// <see cref="ServiceResultException"/> with <see cref="StatusCodes.BadNodeIdInvalid"/>
        /// for any other node. The result is the Method that is the HasComponent target of the
        /// object, also when the request names the declaration on the type definition. On an
        /// ObjectType, only a Method without a ModellingRule can be called; return <c>null</c>
        /// for an instance declaration. A thrown <see cref="ServiceResultException"/> is the
        /// result of the call.
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the Call request.</param>
        /// <param name="methodToCall">The call.</param>
        /// <param name="objectHandle">
        /// The handle of the object returned by <see cref="GetManagerHandleAsync"/>, or
        /// <c>null</c> when <paramref name="objectNode"/> is the in-memory object.
        /// </param>
        /// <param name="objectNode">
        /// The in-memory object the routing resolved, or <c>null</c> when
        /// <paramref name="objectHandle"/> still has to be validated.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The method, or <c>null</c> when the object has no such method.</returns>
        ValueTask<MethodState?> FindMethodStateAsync(
            OperationContext context,
            CallMethodRequest methodToCall,
            NodeHandle? objectHandle,
            NodeState? objectNode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Registers a node as a root notifier, so events it reports reach
        /// subscribers of the Server object.
        /// </summary>
        /// <remarks>
        /// Synchronous so it can run under the caller's locks.
        /// </remarks>
        /// <param name="notifier">The notifier to register.</param>
        void AddRootNotifier(NodeState notifier);

        /// <summary>
        /// Returns the NamespaceUris for the Nodes belonging to the NodeManager.
        /// </summary>
        /// <remarks>
        /// <para>By default the MasterNodeManager uses the namespaceIndex to determine who owns an Node.</para>
        /// <para>
        /// Servers that do not wish to partition their address space this way must provide their own
        /// implementation of MasterNodeManager.GetManagerHandle().
        /// </para>
        /// <para>NodeManagers which depend on a custom partitioning scheme must return a null value.</para>
        /// </remarks>
        IEnumerable<string> NamespaceUris { get; }

        /// <summary>
        /// Creates the address space by loading any configuration information and connecting to an underlying system (if applicable).
        /// </summary>
        /// <param name="externalReferences">
        /// Receives the references the node manager needs on nodes of other node managers. Every node
        /// manager gets a set of its own, tagged with it as <see cref="ExternalReferences.Publisher"/>.
        /// </param>
        /// <param name="cancellationToken">Cancels the activation.</param>
        /// <remarks>
        /// A node manager owns a set of nodes. These nodes may be known in advance or they may be stored in an
        /// external system are retrived on demand. These nodes may have two way references to nodes that are owned
        /// by other node managers. In these cases, the node managers only manage one half of those references. The
        /// other half of the reference is declared in <paramref name="externalReferences"/>.
        /// </remarks>
        ValueTask CreateAddressSpaceAsync(
            ExternalReferences externalReferences,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Returns the metadata associated with the node.
        /// </summary>
        /// <remarks>
        /// Returns null if the node does not exist.
        /// </remarks>
        ValueTask<NodeMetadata?> GetNodeMetadataAsync(
            OperationContext context,
            NodeHandle targetHandle,
            BrowseResultMask resultMask,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes the address by releasing all resources and disconnecting from any underlying system.
        /// </summary>
        ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Returns the handle that identifies the node to the node manager.
        /// </summary>
        /// <returns>A node handle, null if the node manager does not recognize the node id.</returns>
        /// <remarks>
        /// The method must not block by querying an underlying system. If the node manager wraps an
        /// underlying system then it must check to see if it recognizes the syntax of the node id.
        /// The handle in this case may be unvalidated and carry a partially parsed version of the
        /// node id (<see cref="NodeHandle.ParsedNodeId"/>); a node manager that needs more state per
        /// handle derives from <see cref="NodeHandle"/>. The runtime passes the handle back to the
        /// node manager that returned it, in the operations of the services and in the other
        /// members that take a handle.
        /// </remarks>
        ValueTask<NodeHandle?> GetManagerHandleAsync(NodeId nodeId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Adds the references other node managers declared on nodes of this node manager.
        /// </summary>
        /// <param name="references">
        /// The declared references; they may include references on nodes this node manager does not own.
        /// </param>
        /// <param name="cancellationToken">Cancels the operation.</param>
        /// <remarks>
        /// The node manager adds the references whose source it owns, unless they exist, and ignores the others.
        /// </remarks>
        ValueTask AddReferencesAsync(
            ExternalReferences references,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes a reference.
        /// </summary>
        ValueTask<ServiceResult> DeleteReferenceAsync(
            NodeHandle sourceHandle,
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId,
            bool deleteBidirectional,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Called when the session is closed.
        /// </summary>
        ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Called when a session is activated and the user identity has changed.
        /// Implementations should invalidate any cached role permissions for monitored items
        /// belonging to the session so that permissions are re-evaluated on the next data change.
        /// </summary>
        ValueTask SessionActivatedAsync(
            OperationContext context,
            NodeId sessionId,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Returns true if the node is in the view.
        /// </summary>
        ValueTask<bool> IsNodeInViewAsync(
            OperationContext context,
            NodeId viewId,
            NodeHandle nodeHandle,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Returns the metadata needed for validating permissions, associated with the node with
        /// the option to optimize services by using a cache.
        /// </summary>
        /// <remarks>
        /// Returns null if the node does not exist.
        /// It should return null in case the implementation wishes to handover the task to the parent GetNodeMetadataAsync
        /// </remarks>
        ValueTask<NodeMetadata?> GetPermissionMetadataAsync(
            OperationContext context,
            NodeHandle targetHandle,
            BrowseResultMask resultMask,
            Dictionary<NodeId, Variant[]> uniqueNodesServiceAttributesCache,
            bool permissionsOnly,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Tells the NodeManager to report events from the specified notifier.
        /// </summary>
        /// <remarks>
        /// This method may be called multiple times for the name monitoredItemId if the
        /// context for that MonitoredItem changes (i.e. UserIdentity and/or Locales).
        /// </remarks>
        ValueTask<ServiceResult> SubscribeToEventsAsync(
            OperationContext context,
            NodeHandle sourceId,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Restore a set of monitored items after a restart.
        /// </summary>
        ValueTask RestoreMonitoredItemsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Validates if the specified event monitored item has enough permissions to receive the specified event
        /// </summary>
        ValueTask<ServiceResult> ValidateEventRolePermissionsAsync(
            IEventMonitoredItem monitoredItem,
            IFilterTarget filterTarget,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Validates Role permissions for the specified NodeId
        /// </summary>
        ValueTask<ServiceResult> ValidateRolePermissionsAsync(
           OperationContext operationContext,
           NodeId nodeId,
           PermissionType requestedPermission,
           CancellationToken cancellationToken = default);

        /// <summary>
        /// Returns <c>true</c> if the specified node has opted into
        /// multiple event consumer task handling.
        /// </summary>
        /// <param name="nodeId">The <see cref="NodeId"/> to check.</param>
        bool IsMultipleEventConsumerNode(NodeId nodeId);
    }

    /// <summary>
    /// Stores metadata required to process requests related to a node.
    /// </summary>
    public class NodeMetadata
    {
        /// <summary>
        /// Initializes the object with its handle and NodeId.
        /// </summary>
        /// <param name="handle">
        /// The handle of the node, or <c>null</c> when the metadata describes an in-memory
        /// node that was resolved without a handle.
        /// </param>
        /// <param name="nodeId">The canonical NodeId of the node.</param>
        public NodeMetadata(NodeHandle? handle, NodeId nodeId)
        {
            Handle = handle;
            NodeId = nodeId;
        }

        /// <summary>
        /// The handle assigned by the NodeManager that owns the Node; <c>null</c> when the
        /// metadata describes an in-memory node that was resolved without a handle.
        /// </summary>
        public NodeHandle? Handle { get; }

        /// <summary>
        /// The canonical NodeId for the Node.
        /// </summary>
        public NodeId NodeId { get; }

        /// <summary>
        /// The NodeClass for the Node.
        /// </summary>
        public NodeClass NodeClass { get; set; }

        /// <summary>
        /// The BrowseName for the Node.
        /// </summary>
        public QualifiedName BrowseName { get; set; }

        /// <summary>
        /// The DisplayName for the Node.
        /// </summary>
        public LocalizedText DisplayName { get; set; }

        /// <summary>
        /// The type definition for the Node (if one exists).
        /// </summary>
        public ExpandedNodeId TypeDefinition { get; set; }

        /// <summary>
        /// The modelling for the Node (if one exists).
        /// </summary>
        public NodeId ModellingRule { get; set; }

        /// <summary>
        /// Specifies which attributes are writeable.
        /// </summary>
        public AttributeWriteMask WriteMask { get; set; }

        /// <summary>
        /// Whether the Node can be used with event subscriptions or for historial event queries.
        /// </summary>
        public byte EventNotifier { get; set; }

        /// <summary>
        /// Whether the Node can be use to read or write current or historical values.
        /// </summary>
        public byte AccessLevel { get; set; }

        /// <summary>
        /// Whether the Node is a Method that can be executed.
        /// </summary>
        public bool Executable { get; set; }

        /// <summary>
        /// The DataType of the Value attribute for Variable or VariableType nodes.
        /// </summary>
        public NodeId DataType { get; set; }

        /// <summary>
        /// The ValueRank for the Value attribute for Variable or VariableType nodes.
        /// </summary>
        public int ValueRank { get; set; }

        /// <summary>
        /// The ArrayDimensions for the Value attribute for Variable or VariableType nodes.
        /// </summary>
        public ArrayOf<uint> ArrayDimensions { get; set; }

        /// <summary>
        /// Specifies the AccessRestrictions that apply to a Node.
        /// </summary>
        /// <remarks>
        /// For the nodes of an <see cref="INodeProvider"/> a value that is set, also
        /// <see cref="AccessRestrictionType.None"/>, replaces the default of the namespace. The default
        /// applies to a node whose metadata does not set the property.
        /// </remarks>
        public AccessRestrictionType AccessRestrictions
        {
            get => m_accessRestrictions ?? AccessRestrictionType.None;
            set => m_accessRestrictions = value;
        }

        /// <summary>
        /// Whether the node has AccessRestrictions of its own.
        /// </summary>
        internal bool HasAccessRestrictions => m_accessRestrictions.HasValue;

        /// <summary>
        /// The value reflects the DefaultAccessRestrictions Property of the NamespaceMetadata Object for the Namespace
        /// to which the Node belongs.
        /// </summary>
        public AccessRestrictionType DefaultAccessRestrictions { get; set; }

        /// <summary>
        /// The RolePermissions for the Node.
        /// Specifies the Permissions that apply to a Node for all Roles which have access to the Node.
        /// </summary>
        public ArrayOf<RolePermissionType> RolePermissions { get; set; }

        /// <summary>
        /// The DefaultRolePermissions of the Node's name-space meta-data
        /// The value reflects the DefaultRolePermissions Property from the NamespaceMetadata Object associated with the Node.
        /// </summary>
        public ArrayOf<RolePermissionType> DefaultRolePermissions { get; set; }

        /// <summary>
        /// The UserRolePermissions of the Node.
        /// Specifies the Permissions that apply to a Node for all Roles granted to current Session.
        /// </summary>
        public ArrayOf<RolePermissionType> UserRolePermissions { get; set; }

        /// <summary>
        /// The DefaultUserRolePermissions of the Node.
        /// The value reflects the DefaultUserRolePermissions Property from the NamespaceMetadata Object associated with the Node.
        /// </summary>
        public ArrayOf<RolePermissionType> DefaultUserRolePermissions { get; set; }

        /// <summary>
        /// Indicates this node is part of a type hierarchy (ObjectType/VariableType
        /// or a child thereof). Type hierarchy nodes bypass access restriction and
        /// role permission validation.
        /// </summary>
        public bool IsPartOfTypeHierarchy { get; set; }

        /// <summary>
        /// Returns the metadata with the defaults the namespace of the node configures; this
        /// object, which its node manager may share between requests, is not changed. Default
        /// AccessRestrictions are left out when the node has its own, also those its metadata came with.
        /// </summary>
        internal NodeMetadata WithNamespaceDefaults(in NamespaceDefaultPermissions defaults)
        {
            AccessRestrictionType restrictions = HasAccessRestrictions
                ? AccessRestrictionType.None
                : defaults.HasDefaultAccessRestrictions
                    ? defaults.DefaultAccessRestrictions
                    : DefaultAccessRestrictions;
            if (restrictions == DefaultAccessRestrictions &&
                !defaults.HasDefaultRolePermissions &&
                !defaults.HasDefaultUserRolePermissions)
            {
                return this;
            }
            var copy = (NodeMetadata)MemberwiseClone();
            copy.DefaultAccessRestrictions = restrictions;
            if (defaults.HasDefaultRolePermissions)
            {
                copy.DefaultRolePermissions = defaults.DefaultRolePermissions;
            }
            if (defaults.HasDefaultUserRolePermissions)
            {
                copy.DefaultUserRolePermissions = defaults.DefaultUserRolePermissions;
            }
            return copy;
        }

        /// <summary>
        /// Returns the metadata with a NodeClass; this object, which its node manager may share between
        /// requests, is not changed.
        /// </summary>
        internal NodeMetadata WithDefaultNodeClass(NodeClass nodeClass)
        {
            if (NodeClass != NodeClass.Unspecified)
            {
                return this;
            }
            var copy = (NodeMetadata)MemberwiseClone();
            copy.NodeClass = nodeClass;
            return copy;
        }

        /// <summary>
        /// Returns the metadata a user gets for a node, limited to what the node itself allows: a role has a
        /// permission only when both grant it, and the access restrictions of both apply. Both come with the
        /// defaults of the namespace. This object, which its node manager may share between requests, is not
        /// changed.
        /// </summary>
        /// <param name="node">
        /// The metadata of the node itself. Role permissions for a user do not count there, and without other
        /// ones it does not limit the roles.
        /// </param>
        /// <param name="serverDefault">The role permissions the server applies to a node without any.</param>
        internal NodeMetadata LimitedTo(NodeMetadata node, ArrayOf<RolePermissionType> serverDefault)
        {
            var copy = (NodeMetadata)MemberwiseClone();
            copy.IsPartOfTypeHierarchy = IsPartOfTypeHierarchy && node.IsPartOfTypeHierarchy;
            copy.AccessRestrictions = GetAccessRestrictions(this) | GetAccessRestrictions(node);
            copy.DefaultAccessRestrictions = AccessRestrictionType.None;
            ArrayOf<RolePermissionType> allowed = GetRolePermissions(node);
            if (!allowed.IsEmpty)
            {
                ArrayOf<RolePermissionType> granted = GetRolePermissions(this);
                if (granted.IsEmpty && UserRolePermissions.IsEmpty && DefaultUserRolePermissions.IsEmpty)
                {
                    granted = serverDefault;
                }
                copy.RolePermissions = granted.IsEmpty
                    ? allowed
                    : NodeManagerRequestValidation.IntersectRolePermissions(granted, allowed);
            }
            return copy;

            static AccessRestrictionType GetAccessRestrictions(NodeMetadata metadata)
            {
                return metadata.AccessRestrictions != AccessRestrictionType.None
                    ? metadata.AccessRestrictions
                    : metadata.DefaultAccessRestrictions;
            }

            static ArrayOf<RolePermissionType> GetRolePermissions(NodeMetadata metadata)
            {
                return metadata.RolePermissions.IsEmpty ? metadata.DefaultRolePermissions : metadata.RolePermissions;
            }
        }

        private AccessRestrictionType? m_accessRestrictions;
    }
}
