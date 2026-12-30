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
    /// <see cref="ICallableNodeProvider"/> and <see cref="IExternalReferenceTarget"/>. An
    /// operation for a capability the provider does not implement is answered by the host
    /// (<c>Bad_NotWritable</c>, <c>Bad_NotImplemented</c>) and never reaches it.
    /// </para>
    /// <para>
    /// The host owns the data change monitored items on the provider's nodes: it samples them with
    /// <see cref="ReadAsync"/> at the rates of the server, applies deadbands, restores the items of
    /// durable subscriptions after a restart and keeps the items when the provider is replaced at
    /// runtime.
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
        /// The metadata describes the node and, for a user, also what that user may do of it:
        /// </para>
        /// <list type="table">
        /// <listheader>
        /// <term>The node</term>
        /// <description>The user of the <paramref name="context"/></description>
        /// </listheader>
        /// <item>
        /// <term><see cref="NodeMetadata.AccessLevel"/>, for the Value of a Variable</term>
        /// <description><see cref="NodeMetadata.UserAccessLevel"/></description>
        /// </item>
        /// <item>
        /// <term><see cref="NodeMetadata.WriteMask"/>, for writes of other attributes</term>
        /// <description><see cref="NodeMetadata.UserWriteMask"/></description>
        /// </item>
        /// <item>
        /// <term><see cref="NodeMetadata.Executable"/>, for a Method</term>
        /// <description><see cref="NodeMetadata.UserExecutable"/></description>
        /// </item>
        /// <item>
        /// <term><see cref="NodeMetadata.RolePermissions"/></term>
        /// <description><see cref="NodeMetadata.UserRolePermissions"/></description>
        /// </item>
        /// </list>
        /// <para>
        /// The host enforces both. An attribute of the node that is not set denies the access, except
        /// the RolePermissions. One of the user that is not set does not limit the user any further, so
        /// a provider that does not distinguish users leaves the second column out. The client gets
        /// <c>Bad_UserAccessDenied</c> when the node allows the access and the user may not have it, and
        /// for example <c>Bad_NotReadable</c> when the node does not allow it to anybody.
        /// </para>
        /// <para>
        /// The default permissions the namespace configures in the server apply to a node without
        /// permissions of its own; the provider does not have to set them.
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
        /// <param name="context">
        /// The context of the user the operation runs for, or null when the server asks for itself.
        /// </param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="cancellationToken">Cancels the lookup.</param>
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
        /// The host also reads the values of monitored items here. It reads the MinimumSamplingInterval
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
        /// The configuration of the server, whose limits apply to the monitored items on the nodes of the
        /// provider. A node manager factory receives it together with the context.
        /// </param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public static IAsyncNodeManager Host(
            INodeProviderContext context,
            INodeProvider provider,
            ApplicationConfiguration configuration)
        {
            return new SampledNodeProviderNodeManager(
                context ?? throw new ArgumentNullException(nameof(context)),
                provider ?? throw new ArgumentNullException(nameof(provider)),
                configuration ?? throw new ArgumentNullException(nameof(configuration)));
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
