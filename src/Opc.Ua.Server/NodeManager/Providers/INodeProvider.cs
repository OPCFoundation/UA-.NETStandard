// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One reference of a node, as a raw provider reports it.
    /// </summary>
    /// <param name="ReferenceTypeId">The reference type.</param>
    /// <param name="IsInverse">Whether the reference is inverse as seen from the node.</param>
    /// <param name="TargetId">The target; a node of this provider, of another provider, or of another server.</param>
    public readonly record struct ProviderReference(
        NodeId ReferenceTypeId,
        bool IsInverse,
        ExpandedNodeId TargetId);

    /// <summary>
    /// The raw tier: a provider for a backend that does not keep <see cref="NodeState"/>
    /// objects (an aggregating or proxy server, a database, a device gateway).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host wraps the provider in a node manager
    /// (<see cref="NodeProviders.CreateFactory(Func{INodeProviderContext, ApplicationConfiguration, INodeProvider})"/>)
    /// so routing, permissions, paging, the node manager lifecycle and namespace
    /// ownership work as for every other node manager. The provider answers three
    /// questions about its nodes - does a NodeId exist (<see cref="ResolveAsync"/>), what
    /// are its attributes (<see cref="GetMetadataAsync"/>, <see cref="ReadAsync"/>) and what
    /// are its references (<see cref="GetReferencesAsync"/>) - and the host derives
    /// Browse, BrowseNext and TranslateBrowsePathsToNodeIds from those answers, so the
    /// three services always agree.
    /// </para>
    /// <para>
    /// Everything else is opt-in: <see cref="IWritableNodeProvider"/>,
    /// <see cref="ICallableNodeProvider"/>, <see cref="IMonitoringNodeProvider"/> and
    /// <see cref="IExternalReferenceTarget"/>. The host samples the monitored items of a provider
    /// that does not monitor its nodes itself, and answers an operation for any other capability
    /// the provider does not implement (<c>Bad_NotWritable</c>, <c>Bad_NotImplemented</c>).
    /// </para>
    /// <para>
    /// The read and write members receive the routed operation slices of the request
    /// (<see cref="ReadOperation"/>, <see cref="WriteOperation"/>); each operation is
    /// one of the provider's own nodes, whose permissions, AccessLevel and WriteMask the
    /// host has checked. The provider sets a result or an error on every operation, except for
    /// reads the metadata answers (<see cref="ReadAsync"/>).
    /// </para>
    /// </remarks>
    public interface INodeProvider
    {
        /// <summary>
        /// The namespaces the provider owns; the first is its default namespace.
        /// </summary>
        ArrayOf<string> NamespaceUris { get; }

        /// <summary>
        /// Starts the provider: connect to the backend, and declare the references the
        /// provider needs on nodes of other providers (for example an <c>Organizes</c>
        /// reference from the Objects folder to the provider's root).
        /// </summary>
        /// <param name="context">What the provider may use of the server.</param>
        /// <param name="references">The set the provider declares its external references in.</param>
        /// <param name="cancellationToken">Cancels the start.</param>
        ValueTask StartAsync(
            INodeProviderContext context,
            ExternalReferences references,
            CancellationToken cancellationToken);

        /// <summary>
        /// Stops the provider and releases the backend.
        /// </summary>
        ValueTask StopAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Returns a handle when the NodeId is one of the provider's nodes, or null.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Must not block on I/O for well-formed ids the provider cannot answer
        /// cheaply: return an unvalidated handle (<see cref="NodeHandle.Validated"/> false)
        /// and let <see cref="GetMetadataAsync"/> return null for nodes that do not exist.
        /// </para>
        /// <para>
        /// A handle claims the node: when several node managers share a namespace, the server
        /// asks no other one after the first handle. Return an unvalidated handle only for an id
        /// that can be no node of another node manager, and null for every id outside the
        /// provider's part of the namespace.
        /// </para>
        /// </remarks>
        ValueTask<NodeHandle?> ResolveAsync(NodeId nodeId, CancellationToken cancellationToken);

        /// <summary>
        /// The attributes the host needs to route, check the access and describe the
        /// node in Browse results, or null when the node does not exist.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The host enforces what the metadata says, so an attribute that is not set denies the
        /// access: <see cref="NodeMetadata.AccessLevel"/> for the Value of a Variable,
        /// <see cref="NodeMetadata.WriteMask"/> for writes of other attributes and
        /// <see cref="NodeMetadata.Executable"/> for a Method. The default permissions the
        /// namespace configures in the server apply to a node without permissions of its own;
        /// the provider does not have to set them.
        /// </para>
        /// <para>
        /// These three attributes can depend on the user: with a <paramref name="context"/> they
        /// are the UserAccessLevel, UserWriteMask and UserExecutable of its user, and with a null
        /// context those of the node. A provider that does not distinguish users returns the same
        /// for both. The host asks for both, for the node last, and an access needs both: it answers
        /// <c>Bad_UserAccessDenied</c> when only the user is denied. The same holds for the
        /// <see cref="NodeMetadata.RolePermissions"/> and the <see cref="NodeMetadata.AccessRestrictions"/>:
        /// a role has a permission only when both grant it, and the restrictions of both apply. A node
        /// whose metadata for a null context has no role permissions, nor its namespace, does not limit
        /// those for the user.
        /// </para>
        /// <para>
        /// Set <see cref="NodeMetadata.AccessRestrictions"/> only when the node has restrictions of
        /// its own: a value that is set, also none, replaces the default of the namespace.
        /// </para>
        /// <para>
        /// The host asks more than once per operation, so keep the metadata of a remote backend
        /// in a cache.
        /// </para>
        /// </remarks>
        ValueTask<NodeMetadata?> GetMetadataAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken);

        /// <summary>
        /// Every reference of the node, forward and inverse. The host filters by
        /// direction, reference type and view, pages the result and fills the target
        /// attributes.
        /// </summary>
        /// <remarks>
        /// The host does not copy the array. It keeps the array and a position in it while a client
        /// pages through the references, so the array must not change after it was returned.
        /// </remarks>
        ValueTask<ArrayOf<ProviderReference>> GetReferencesAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken);

        /// <summary>
        /// Reads attributes of the provider's nodes.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The provider answers the Value attribute. It can leave every other operation alone: the
        /// host then answers with the metadata of the node, or with <c>Bad_AttributeIdInvalid</c>
        /// when the metadata does not hold the attribute. Attributes that
        /// <see cref="NodeMetadata"/> has no member for, such as Description,
        /// MinimumSamplingInterval or IsAbstract, are the provider's to answer.
        /// </para>
        /// <para>
        /// The host also reads the values of monitored items here, unless the provider monitors its
        /// nodes itself (<see cref="IMonitoringNodeProvider"/>). It reads the MinimumSamplingInterval
        /// for itself, with a context that has no Session and no user
        /// (<see cref="OperationContext.IsServerInitiated"/>).
        /// </para>
        /// </remarks>
        ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// A raw provider whose nodes can be written.
    /// </summary>
    public interface IWritableNodeProvider : INodeProvider
    {
        /// <summary>
        /// Writes attributes of the provider's nodes; sets an error on every operation
        /// (null or <c>Good</c> for success).
        /// </summary>
        /// <remarks>
        /// The host refuses a write of a StatusCode or SourceTimestamp the AccessLevel does not
        /// allow, and reports the audit event of every write; the event has no old value.
        /// </remarks>
        ValueTask WriteAsync(
            OperationContext context,
            ReadOnlyMemory<WriteOperation> operations,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// A raw provider whose methods can be called.
    /// </summary>
    /// <remarks>
    /// The host checks that the object of each call is an Object or ObjectType and that the
    /// method is an executable Method, checks the Call permission on both, and passes the
    /// calls to <see cref="CallAsync"/>. A client can name the method of the object or its
    /// declaration on the type or a supertype, which can be nodes of other providers;
    /// <see cref="CallOperation.Method"/> is the component of the object with the name of the
    /// declaration, or the declaration when the object has no such component. The host finds the
    /// methods with <see cref="INodeProvider.GetReferencesAsync"/> and answers
    /// <c>Bad_MethodInvalid</c> when neither the object nor its type has the method as a component.
    /// The provider sets a result or an error on every operation. The outputs count
    /// towards the size limit of the response: <see cref="CallOperation.Error"/> is
    /// <c>Bad_ResponseTooLarge</c> after a result that exceeds it. The whole Call then fails, so
    /// the provider should not run the remaining methods. The host reports the audit event of a
    /// call it refuses. The provider reports the one of a call it runs, because it knows which
    /// input arguments are secret.
    /// </remarks>
    public interface ICallableNodeProvider : INodeProvider
    {
        /// <summary>
        /// Calls methods of the provider's objects.
        /// </summary>
        ValueTask CallAsync(
            OperationContext context,
            ReadOnlyMemory<CallOperation> operations,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// A raw provider that creates the data change monitored items on its nodes itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Most providers do not need this. Without it the host owns the items: it samples the nodes
    /// with <see cref="INodeProvider.ReadAsync"/> at the rates of the server, applies deadbands,
    /// restores the items of durable subscriptions after a restart and keeps the items when the
    /// provider is replaced at runtime. Implement it for a backend that pushes its changes or that
    /// has to see the parameters of every item, for example to forward them to another server.
    /// </para>
    /// <para>
    /// The provider creates its items with the <see cref="IProviderMonitoredItemFactory"/> of the
    /// request and reports values with <see cref="ISampledDataChangeMonitoredItem"/>, from the
    /// moment an item exists. The host checks the permissions and the AccessLevel for the current
    /// user of the subscription before it queues a value. A denied item reports the status only:
    /// an item on a Variable that is not readable is created and reports <c>Bad_NotReadable</c>
    /// (OPC 10000-4 5.13.2.1). The result of an operation has to be the item the factory created
    /// for it. The host refuses any other one with <c>Bad_NotSupported</c> and has the provider
    /// delete the items of the request that are not a result, except items that belong to another
    /// request.
    /// </para>
    /// <para>
    /// The values reach the client as the provider reports them, except those of the
    /// UserRolePermissions, UserAccessLevel, UserExecutable and UserWriteMask. These depend on the
    /// user, whom the provider does not know when it reports a value, so for them a report only tells
    /// that the attribute changed: the host then reads it with
    /// <see cref="INodeProvider.ReadAsync"/> for the current user of the subscription. The provider
    /// has to return the new value from there before it reports it. The provider applies the
    /// <see cref="ISampledDataChangeMonitoredItem.IndexRange"/> and the
    /// <see cref="ISampledDataChangeMonitoredItem.DataEncoding"/> of each item to its own copy of the
    /// value before it reports it, for example with
    /// <see cref="BaseVariableState.ApplyIndexRangeAndDataEncoding"/>, and reports the error of a
    /// value it cannot transform, such as <c>Bad_IndexRangeNoData</c>, instead of the value.
    /// </para>
    /// <para>
    /// The host checks that the node has the monitored attribute and validates the filters of the
    /// requests, so the provider only gets valid ones. The user must be allowed to read the EURange
    /// property for a deadband in percent. A new item applies its filter; the
    /// <see cref="IProviderMonitoredItemModifier"/> of a request applies a changed one. The items
    /// refuse <see cref="ISampledDataChangeMonitoredItem.ModifyAttributes"/> with
    /// <c>Bad_NotSupported</c>, because the host did not validate its parameters. The host answers
    /// an aggregate with <c>Bad_MonitoredItemFilterUnsupported</c>, because nothing calculates it
    /// from the values a provider reports.
    /// </para>
    /// <para>
    /// The items cannot leave the provider that created them. The host refuses items of a
    /// durable subscription with <c>Bad_NotSupported</c>, because they could not be restored
    /// after a restart. The server refuses to reload or remove the provider at runtime with a
    /// <see cref="NotSupportedException"/> while clients monitor its nodes.
    /// </para>
    /// </remarks>
    public interface IMonitoringNodeProvider :
        INodeProvider,
        IDeleteMonitoredItemsAsyncNodeManager,
        ISetMonitoringModeAsyncNodeManager,
        ITransferMonitoredItemsAsyncNodeManager
    {
        /// <summary>
        /// Creates data change monitored items on the provider's nodes.
        /// </summary>
        /// <param name="context">The context of the request.</param>
        /// <param name="items">Creates the items of the request.</param>
        /// <param name="operations">
        /// The items to create; set an error on those the provider does not create. The host answers an
        /// operation the provider reports as Good without an item with <c>Bad_NotSupported</c>.
        /// </param>
        /// <param name="cancellationToken">Cancels the request.</param>
        ValueTask CreateMonitoredItemsAsync(
            OperationContext context,
            IProviderMonitoredItemFactory items,
            ReadOnlyMemory<MonitoredItemCreateOperation> operations,
            CancellationToken cancellationToken);

        /// <summary>
        /// Modifies monitored items of the provider.
        /// </summary>
        /// <param name="context">The context of the request.</param>
        /// <param name="items">Modifies the items of the request.</param>
        /// <param name="operations">
        /// The items to modify; set an error on those the provider does not modify.
        /// </param>
        /// <param name="cancellationToken">Cancels the request.</param>
        ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            IProviderMonitoredItemModifier items,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Creates the monitored items of one request for an <see cref="IMonitoringNodeProvider"/>.
    /// </summary>
    /// <remarks>
    /// The items belong to the node manager that hosts the provider, also when several node
    /// managers share its namespace, and check the access of the subscriber for every value.
    /// </remarks>
    public interface IProviderMonitoredItemFactory
    {
        /// <summary>
        /// The subscription the items are created for.
        /// </summary>
        uint SubscriptionId { get; }

        /// <summary>
        /// The publishing interval of the subscription in milliseconds.
        /// </summary>
        double PublishingInterval { get; }

        /// <summary>
        /// The timestamps the client wants; the items apply it.
        /// </summary>
        TimestampsToReturn TimestampsToReturn { get; }

        /// <summary>
        /// Creates the monitored item of an operation and sets it as the result of the operation.
        /// </summary>
        /// <remarks>
        /// The item applies the filter the client requests, which the host validated before.
        /// </remarks>
        /// <param name="operation">The operation, which holds the parameters the client requests.</param>
        /// <param name="samplingInterval">
        /// The sampling interval in milliseconds, or a negative one for the publishing interval. The host
        /// raises it to the MinSupportedSamplingInterval of the server and the MinimumSamplingInterval of
        /// the node. Sample the source with the SamplingInterval of the returned item.
        /// </param>
        /// <param name="queueSize">
        /// The revised queue size. The host reduces it to the MaxNotificationQueueSize of the server.
        /// </param>
        /// <returns>The item the provider reports its values to.</returns>
        /// <exception cref="ArgumentException">The operation is not part of the request.</exception>
        /// <exception cref="InvalidOperationException">The request has completed.</exception>
        ISampledDataChangeMonitoredItem Create(
            MonitoredItemCreateOperation operation,
            double samplingInterval,
            uint queueSize);
    }

    /// <summary>
    /// Modifies the monitored items of one request for an <see cref="IMonitoringNodeProvider"/>.
    /// </summary>
    public interface IProviderMonitoredItemModifier
    {
        /// <summary>
        /// The timestamps the client wants; the items apply it.
        /// </summary>
        TimestampsToReturn TimestampsToReturn { get; }

        /// <summary>
        /// Modifies the monitored item of an operation and sets the result of the operation.
        /// </summary>
        /// <remarks>
        /// The item applies the parameters the client requests, with the filter the host validated
        /// for this operation, in one step. The host answers an operation the provider reports as
        /// Good without this call with <c>Bad_NotSupported</c>.
        /// </remarks>
        /// <param name="operation">The operation, which holds the item and the requested parameters.</param>
        /// <param name="samplingInterval">
        /// The sampling interval in milliseconds, or a negative one for the publishing interval. The host
        /// raises it to the MinSupportedSamplingInterval of the server and the MinimumSamplingInterval of
        /// the node. Sample the source with the SamplingInterval the item has afterwards.
        /// </param>
        /// <param name="queueSize">
        /// The revised queue size. The host reduces it to the MaxNotificationQueueSize of the server.
        /// </param>
        /// <exception cref="ArgumentException">The operation is not part of the request.</exception>
        /// <exception cref="InvalidOperationException">The request has completed.</exception>
        void Modify(MonitoredItemModifyOperation operation, double samplingInterval, uint queueSize);
    }

    /// <summary>
    /// A raw provider that keeps references other providers declare on its nodes.
    /// </summary>
    /// <remarks>
    /// When the provider is reloaded at runtime, the host adds the references that are still
    /// declared to the replacement. Without this capability the host logs a warning for the
    /// references other providers declare on the provider's nodes at startup, and refuses those
    /// added later with <c>Bad_NotSupported</c>.
    /// <para>
    /// The host names a target on this server with its namespace index. It makes one call at a time,
    /// so a call must not wait for another change of a reference on a node of the provider. From the
    /// preparation of a reload until the last request of the replaced provider has completed, both
    /// providers get every change: first the one that is replaced, then the replacement. When one of
    /// them throws, the host takes the change back at the others with the opposite call.
    /// </para>
    /// </remarks>
    public interface IExternalReferenceTarget
    {
        /// <summary>
        /// Adds references other providers declare on nodes of this provider. The host leaves out
        /// every source for which <see cref="INodeProvider.ResolveAsync"/> returns no handle.
        /// </summary>
        /// <remarks>
        /// A node can have one of the references already, and must not get it twice: the host also
        /// adds a reference again when its removal failed.
        /// </remarks>
        ValueTask AddReferencesAsync(ExternalReferences references, CancellationToken cancellationToken);

        /// <summary>
        /// Removes a reference another provider withdrew.
        /// </summary>
        /// <returns>
        /// Whether the reference existed. The host takes a reference that is already gone as
        /// removed; throw when the reference exists and cannot be removed.
        /// </returns>
        ValueTask<bool> RemoveReferenceAsync(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Registers raw providers with a server.
    /// </summary>
    public static class NodeProviders
    {
        /// <summary>
        /// A node manager factory that hosts the provider <paramref name="create"/> returns.
        /// </summary>
        /// <param name="create">Creates the provider for a host context.</param>
        /// <param name="namespaceUris">
        /// The namespaces of the provider, known before it is created (routing needs them). None when
        /// only the provider knows them.
        /// </param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">A namespace URI is <c>null</c> or empty.</exception>
        public static IAsyncNodeManagerFactory CreateFactory(
            Func<INodeProviderContext, ApplicationConfiguration, INodeProvider> create,
            params string[] namespaceUris)
        {
            if (create == null)
            {
                throw new ArgumentNullException(nameof(create));
            }
            if (namespaceUris == null)
            {
                throw new ArgumentNullException(nameof(namespaceUris));
            }
            foreach (string namespaceUri in namespaceUris)
            {
                if (string.IsNullOrWhiteSpace(namespaceUri))
                {
                    throw new ArgumentException("A namespace URI must not be empty.", nameof(namespaceUris));
                }
            }
            // the caller can change its array later.
            return new NodeProviderFactory(create, [.. namespaceUris]);
        }

        /// <summary>
        /// A node manager factory that hosts the provider <paramref name="create"/> returns.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="create"/> is <c>null</c>.</exception>
        public static IAsyncNodeManagerFactory CreateFactory(
            Func<INodeProviderContext, ApplicationConfiguration, INodeProvider> create)
        {
            return CreateFactory(create, []);
        }

        /// <summary>
        /// Hosts a provider in a node manager the server can route to.
        /// </summary>
        /// <param name="context">The context the host created.</param>
        /// <param name="provider">The provider.</param>
        /// <param name="configuration">
        /// The configuration of the server, whose limits apply to the monitored items of the provider. A
        /// node manager factory receives it together with the context.
        /// </param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public static IAsyncNodeManager Host(
            INodeProviderContext context,
            INodeProvider provider,
            ApplicationConfiguration configuration)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }
            return provider switch
            {
                null => throw new ArgumentNullException(nameof(provider)),
                IMonitoringNodeProvider => new NodeProviderNodeManager(context, provider, configuration),
                _ => new SampledNodeProviderNodeManager(context, provider, configuration)
            };
        }

        private sealed class NodeProviderFactory(
            Func<INodeProviderContext, ApplicationConfiguration, INodeProvider> create,
            string[] namespaceUris) : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => namespaceUris;

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                INodeProvider provider = create(server, configuration) ??
                    throw new InvalidOperationException("The provider factory returned null.");
                return new ValueTask<IAsyncNodeManager>(Host(server, provider, configuration));
            }
        }
    }
}
