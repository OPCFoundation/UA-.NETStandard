// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Identity;

namespace Opc.Ua.Server
{
    /// <summary>
    /// What a node provider (a node manager) may use of the server that
    /// hosts it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host creates one context per provider generation (a reload candidate
    /// gets the context of its staging server) with
    /// <see cref="NodeProviderContext.Create(IServerInternal)"/>. A provider cannot get
    /// from the context back to the server object: everything it may use is a member
    /// here, a member of <see cref="AddressSpace"/> or of <see cref="Services"/>.
    /// </para>
    /// <para>
    /// The members that also exist on the server keep their names, so a provider
    /// that only used them ports by changing the type of its constructor parameter.
    /// </para>
    /// </remarks>
    public interface INodeProviderContext : IAuditEventServer
    {
        /// <summary>
        /// The namespace table of the server.
        /// </summary>
        NamespaceTable NamespaceUris { get; }

        /// <summary>
        /// The server URI table.
        /// </summary>
        StringTable ServerUris { get; }

        /// <summary>
        /// The type tree of the server.
        /// </summary>
        TypeTable TypeTree { get; }

        /// <summary>
        /// The encodeable factory of the server.
        /// </summary>
        IEncodeableFactory Factory { get; }

        /// <summary>
        /// The message context of the server.
        /// </summary>
        IServiceMessageContext MessageContext { get; }

        /// <summary>
        /// The telemetry context (loggers, meters, activity sources).
        /// </summary>
        ITelemetryContext Telemetry { get; }

        /// <summary>
        /// The clock of the server.
        /// </summary>
        TimeProvider TimeProvider { get; }

        /// <summary>
        /// The system context of the server; copy it before changing it.
        /// </summary>
        ServerSystemContext DefaultSystemContext { get; }

        /// <summary>
        /// Whether the server is running.
        /// </summary>
        bool IsRunning { get; }

        /// <summary>
        /// The state of the server.
        /// </summary>
        ServerState CurrentState { get; }

        /// <summary>
        /// The Server object (namespace 0), for root notifiers and server-wide state.
        /// </summary>
        ServerObjectState ServerObject { get; }

        /// <summary>
        /// The nodes and references of the other providers of the server, and the
        /// protocol through which a provider publishes references into them.
        /// </summary>
        IAddressSpaceDirectory AddressSpace { get; }

        /// <summary>
        /// The typed services of the server.
        /// </summary>
        IServerServices Services { get; }

        /// <summary>
        /// Reports an event to the subscribers of the server.
        /// </summary>
        void ReportEvent(IFilterTarget e);

        /// <summary>
        /// Reports an event in the given context.
        /// </summary>
        void ReportEvent(ISystemContext context, IFilterTarget e);

        /// <summary>
        /// Reports an event to the subscribers of the server.
        /// </summary>
        ValueTask ReportEventAsync(IFilterTarget e, CancellationToken cancellationToken = default);

        /// <summary>
        /// Reports an event in the given context.
        /// </summary>
        ValueTask ReportEventAsync(
            ISystemContext context,
            IFilterTarget e,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The address space of the other providers of a server, as one provider sees it.
    /// </summary>
    /// <remarks>
    /// Every member goes through the dispatcher: lookups use the routing table and
    /// service calls use the internal-call path (no session, no permission check
    /// unless the context carries one).
    /// </remarks>
    public interface IAddressSpaceDirectory
    {
        /// <summary>
        /// The providers of the server, in routing order.
        /// </summary>
        IReadOnlyList<IAsyncNodeManager> Providers { get; }

        /// <summary>
        /// The providers that implement <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">The capability interface.</typeparam>
        IEnumerable<T> FindProviders<T>() where T : class;

        /// <summary>
        /// Resolves the owner of a node and its handle.
        /// </summary>
        ValueTask<(NodeHandle? handle, IAsyncNodeManager? owner)> ResolveAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// The in-memory node with the NodeId in any provider, or null.
        /// </summary>
        ValueTask<NodeState?> FindNodeAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Publishes references whose source is <paramref name="sourceId"/> to the
        /// provider that owns the source. References to a source no provider owns are
        /// ignored.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// <c>Bad_NotSupported</c>: the source belongs to a raw provider that is no
        /// <see cref="IExternalReferenceTarget"/>.
        /// </exception>
        ValueTask AddReferencesAsync(
            NodeId sourceId,
            IList<IReference> references,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes references that point at <paramref name="targetId"/> from the
        /// providers that own their sources.
        /// </summary>
        ValueTask DeleteReferencesAsync(
            NodeId targetId,
            IList<IReference> references,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes references from the providers that own their sources.
        /// </summary>
        ValueTask RemoveReferencesAsync(
            List<LocalReference> referencesToRemove,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Routes an additional namespace to <paramref name="provider"/>.
        /// </summary>
        ValueTask RegisterNamespaceAsync(
            string namespaceUri,
            IAsyncNodeManager provider,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Stops routing <paramref name="namespaceUri"/> to <paramref name="provider"/>.
        /// </summary>
        ValueTask<bool> UnregisterNamespaceAsync(
            string namespaceUri,
            IAsyncNodeManager provider,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Browses nodes of any provider.
        /// </summary>
        ValueTask<(ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> BrowseAsync(
            OperationContext context,
            ViewDescription view,
            uint maxReferencesPerNode,
            ArrayOf<BrowseDescription> nodesToBrowse,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Reads attributes of nodes of any provider.
        /// </summary>
        ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)> ReadAsync(
            OperationContext context,
            double maxAge,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<ReadValueId> nodesToRead,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Writes attributes of nodes of any provider.
        /// </summary>
        ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> WriteAsync(
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Calls methods of any provider.
        /// </summary>
        ValueTask<(ArrayOf<CallMethodResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> CallAsync(
            OperationContext context,
            ArrayOf<CallMethodRequest> methodsToCall,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The typed services of a server a provider may use.
    /// </summary>
    public interface IServerServices
    {
        /// <summary>
        /// The server node manager (namespace 0).
        /// </summary>
        IServerNodeManager ServerNodeManager { get; }

        /// <summary>
        /// Server, session and subscription diagnostics.
        /// </summary>
        IServerDiagnostics Diagnostics { get; }

        /// <summary>
        /// Aggregates, modelling rules, conformance units and history capabilities.
        /// </summary>
        IServerCapabilitiesRegistry Capabilities { get; }

        /// <summary>
        /// Part 12 push configuration, when the server has it.
        /// </summary>
        IServerConfigurationService? ServerConfiguration { get; }

        /// <summary>
        /// The namespace metadata of <c>Server/Namespaces</c>.
        /// </summary>
        INamespaceMetadataService? NamespaceMetadata { get; }

        /// <summary>
        /// The role manager.
        /// </summary>
        IRoleManager RoleManager { get; }

        /// <summary>
        /// The identity registry.
        /// </summary>
        IServerIdentityRegistry IdentityRegistry { get; }

        /// <summary>
        /// The user management service, when the server has one.
        /// </summary>
        UserManagement.IUserManagement? UserManagement { get; }

        /// <summary>
        /// The aggregate manager.
        /// </summary>
        AggregateManager AggregateManager { get; }

        /// <summary>
        /// The resource manager (localized strings and status texts).
        /// </summary>
        ResourceManager ResourceManager { get; }

        /// <summary>
        /// The session manager, for providers that tie state to session lifetimes
        /// (locks, per-session views).
        /// </summary>
        ISessionManager SessionManager { get; }

        /// <summary>
        /// A server component registered by type (historians, file systems,
        /// alias name stores, application components), or null.
        /// </summary>
        /// <typeparam name="T">The capability interface.</typeparam>
        T? GetService<T>() where T : class;
    }
}
