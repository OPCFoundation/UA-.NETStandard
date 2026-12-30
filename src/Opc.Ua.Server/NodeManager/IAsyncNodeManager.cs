// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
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
        /// Queues the current state of the retained conditions to event monitored items.
        /// </summary>
        /// <remarks>
        /// The dispatcher passes a node manager only the items it reports events to: the items
        /// on its own notifiers, and the items on the Server object unless the node manager
        /// answered their subscription with <see cref="StatusCodes.BadNotSupported"/>. A node
        /// manager without such items is not called. The monitored items accept events until
        /// the returned task completes.
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="operations">The items this node manager reports events to.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask ConditionRefreshAsync(
            OperationContext context,
            ReadOnlyMemory<ConditionRefreshOperation> operations,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The "TranslateBrowsePathsToNodeIds" service of a node manager.
    /// </summary>
    public interface ITranslateBrowsePathAsyncNodeManager
    {
        /// <summary>
        /// Finds the targets of path elements from source nodes owned by this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every operation is one step of a browse path: a source node owned by this node
        /// manager and the element to follow. The dispatcher checked the Browse permission of
        /// the source node. The node manager adds the matching targets it owns with
        /// <see cref="TranslateOperation.AddTarget"/>, the one that matches the instance
        /// declaration (if applicable) first, and the targets that belong to other node
        /// managers with <see cref="TranslateOperation.AddUnresolvedTarget"/>, whose browse
        /// name the dispatcher checks. An operation without targets has no match; a source or
        /// target node that does not exist is not an error.
        /// </para>
        /// <para>
        /// The dispatcher calls the node manager again for the next steps of the paths. It may
        /// call other node managers for the same request concurrently, but never this node
        /// manager twice at the same time for one request. The operations are valid until the
        /// returned task completes; read <c>operations.Span[i]</c> again after an await (a span
        /// cannot cross an await, the operation struct can).
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="operations">The steps from nodes owned by this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask TranslateBrowsePathsAsync(
            OperationContext context,
            ReadOnlyMemory<TranslateOperation> operations,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Asynchronous handling of the Browse service operation.
    /// </summary>
    public interface IBrowseAsyncNodeManager
    {
        /// <summary>
        /// Returns the references of nodes owned by this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every node passed is owned by this node manager: the dispatcher routes the request
        /// before any node manager is called, checks the Browse permission of the nodes, and
        /// never passes the nodes of other node managers. For every operation the node manager
        /// adds the references that match the parameters of
        /// <see cref="BrowseOperation.ContinuationPoint"/> until
        /// <see cref="BrowseOperation.IsPageFull"/>, and reports
        /// <see cref="BrowseOperation.Complete"/>, <see cref="BrowseOperation.Suspend"/> or
        /// <see cref="BrowseOperation.SetError"/>. An operation without an outcome is answered
        /// with <see cref="StatusCodes.BadNodeIdUnknown"/>.
        /// </para>
        /// <para>
        /// A node manager cannot apply the node class filter to the nodes of other node
        /// managers or fill in their attributes. It adds the reference with the NodeId and the
        /// reference type and sets <see cref="ReferenceDescription.Unfiltered"/>; the dispatcher
        /// fills in the target attributes and drops the reference when the filter does not
        /// match. When that leaves room on the page of a suspended node, the node manager is
        /// called again for it.
        /// </para>
        /// <para>
        /// The dispatcher owns the continuation points: it saves them in the session, passes
        /// them again for a BrowseNext, and disposes them. It may call other node managers for
        /// the same request concurrently, but never this node manager twice at the same time
        /// for one request. The operations are valid until the returned task completes; read
        /// <c>operations.Span[i]</c> again after an await (a span cannot cross an await, the
        /// operation struct can).
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="operations">The nodes to browse that are owned by this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask BrowseAsync(
            OperationContext context,
            ReadOnlyMemory<BrowseOperation> operations,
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
        /// Adds nodes to the namespaces of this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The dispatcher validates the parent, the reference type and the permissions, and
        /// routes a node by the namespace of its requested NodeId, or of its BrowseName when the
        /// server assigns the NodeId. It passes nodes that do not depend on each other in one
        /// call; a node whose parent is added by the same request comes in a later one. The node
        /// managers of a request are called one after the other.
        /// </para>
        /// <para>
        /// The node manager handles the operations in order and reports a result for each; one
        /// that fails does not stop the others. The operations are valid until the returned task
        /// completes.
        /// </para>
        /// </remarks>
        /// <param name="context">The operation context.</param>
        /// <param name="operations">The nodes for this node manager.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        ValueTask AddNodesAsync(
            OperationContext context,
            ReadOnlyMemory<AddNodeOperation> operations,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes nodes owned by this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The dispatcher routes the nodes and checks the permissions. A node whose deletion can
        /// change the permissions of others comes last in its call. An operation can name a node
        /// that an earlier one deleted; its result is
        /// <see cref="StatusCodes.BadNodeIdUnknown"/>.
        /// </para>
        /// <para>
        /// With <see cref="DeleteNodesItem.DeleteTargetReferences"/> the server also removes the
        /// references of other node managers to the deleted node.
        /// </para>
        /// </remarks>
        /// <param name="context">The operation context.</param>
        /// <param name="operations">The nodes to delete.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        ValueTask DeleteNodesAsync(
            OperationContext context,
            ReadOnlyMemory<DeleteNodeOperation> operations,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Adds references whose source nodes are owned by this node manager.
        /// </summary>
        /// <remarks>
        /// The dispatcher validates the references and their permissions, and adds the inverse
        /// reference of a target in this server with an operation for the owner of the target,
        /// which is a second call for the same request when this node manager owns it. When that
        /// fails, it removes the reference again with
        /// <see cref="DeleteReferencesAsync(OperationContext, ReadOnlyMemory{DeleteReferenceOperation}, CancellationToken)"/>.
        /// </remarks>
        /// <param name="context">The operation context.</param>
        /// <param name="operations">The references to add.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        ValueTask AddReferencesAsync(
            OperationContext context,
            ReadOnlyMemory<AddReferenceOperation> operations,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes references whose source nodes are owned by this node manager.
        /// </summary>
        /// <remarks>
        /// The dispatcher routes the references and checks their permissions. For a bidirectional
        /// delete it removes the inverse reference with an operation for the owner of the target;
        /// when that fails, it adds the reference again.
        /// </remarks>
        /// <param name="context">The operation context.</param>
        /// <param name="operations">The references to delete.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        ValueTask DeleteReferencesAsync(
            OperationContext context,
            ReadOnlyMemory<DeleteReferenceOperation> operations,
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
        /// Starts or stops reporting events to monitored items.
        /// </summary>
        /// <remarks>
        /// <para>
        /// An operation names a notifier owned by this node manager, or all event sources of
        /// the node manager (<see cref="EventSubscriptionOperation.IsAllEvents"/>) for a
        /// monitored item on the Server object. The node manager reports the events of the
        /// notifier and of everything below it in the notifier hierarchy.
        /// </para>
        /// <para>
        /// The node manager sets the result of every operation. A notifier it leaves alone is
        /// answered with <see cref="StatusCodes.BadNodeIdUnknown"/>. A node manager without
        /// event sources leaves the all-events operations alone or answers them with
        /// <see cref="StatusCodes.BadNotSupported"/>, which is not a failure of the request.
        /// </para>
        /// <para>
        /// An item can be subscribed again when its context changes (user identity or locales).
        /// When a subscription fails, the dispatcher releases it, so the node manager must accept
        /// the release of an item it does not know. The dispatcher may call other node managers
        /// for the same request concurrently.
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="operations">The changes for this node manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask SubscribeToEventsAsync(
            OperationContext context,
            ReadOnlyMemory<EventSubscriptionOperation> operations,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Restores persisted data monitored items on nodes owned by this node manager.
        /// </summary>
        /// <remarks>
        /// Called at server startup, before clients can connect, once per restored subscription.
        /// The node manager restores or drops every item; an item it leaves alone is restored as
        /// an item whose node does not exist. An exception aborts the restore of the whole
        /// subscription, which keeps its persisted state for the next attempt. The dispatcher may
        /// call other node managers for the same subscription concurrently. The operations are valid
        /// until the returned task completes.
        /// </remarks>
        /// <param name="operations">The items on nodes owned by this node manager.</param>
        /// <param name="savedOwnerIdentity">The persisted identity of the owner of the subscription.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask RestoreMonitoredItemsAsync(
            ReadOnlyMemory<MonitoredItemRestoreOperation> operations,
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
        public AccessRestrictionType AccessRestrictions { get; set; }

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
    }
}
