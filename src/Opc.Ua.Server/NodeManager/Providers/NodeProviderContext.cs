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
    /// Creates the <see cref="INodeProviderContext"/> a host hands to its providers.
    /// </summary>
    /// <remarks>
    /// Host-facing: server startup, the node manager lifecycle and tests create
    /// contexts; providers only receive them.
    /// </remarks>
    public static class NodeProviderContext
    {
        /// <summary>
        /// Creates the context of the providers hosted by <paramref name="server"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="server"/> is <c>null</c>.</exception>
        public static INodeProviderContext Create(IServerInternal server)
        {
            if (server == null)
            {
                throw new ArgumentNullException(nameof(server));
            }
            return new ServerNodeProviderContext(server);
        }

        /// <summary>
        /// Creates the context of the providers hosted by <paramref name="server"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="server"/> is <c>null</c>.</exception>
        public static INodeProviderContext AsNodeProviderContext(this IServerInternal server)
        {
            return Create(server);
        }

        /// <summary>
        /// The server behind a context the host created, for the in-memory
        /// implementation inside this assembly.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// The context was not created by <see cref="Create(IServerInternal)"/>.
        /// </exception>
        internal static IServerInternal GetServer(this INodeProviderContext context)
        {
            return context switch
            {
                ServerNodeProviderContext hosted => hosted.Server,
                null => throw new ArgumentNullException(nameof(context)),
                _ => throw new ArgumentException(
                    "The in-memory node manager needs the context its host created with " +
                    "NodeProviderContext.Create.",
                    nameof(context))
            };
        }
    }

    /// <summary>
    /// The context of the providers of one server (or of one staging server).
    /// </summary>
    internal sealed class ServerNodeProviderContext :
        INodeProviderContext,
        IAddressSpaceDirectory,
        IServerServices
    {
        public ServerNodeProviderContext(IServerInternal server)
        {
            Server = server;
        }

        /// <summary>
        /// The server.
        /// </summary>
        public IServerInternal Server { get; }

        /// <inheritdoc/>
        public NamespaceTable NamespaceUris => Server.NamespaceUris;

        /// <inheritdoc/>
        public StringTable ServerUris => Server.ServerUris;

        /// <inheritdoc/>
        public TypeTable TypeTree => Server.TypeTree;

        /// <inheritdoc/>
        public IEncodeableFactory Factory => Server.Factory;

        /// <inheritdoc/>
        public IServiceMessageContext MessageContext => Server.MessageContext;

        /// <inheritdoc/>
        public ITelemetryContext Telemetry => Server.Telemetry;

        /// <inheritdoc/>
        public TimeProvider TimeProvider =>
            (Server as ITimeProviderProvider)?.TimeProvider ?? TimeProvider.System;

        /// <inheritdoc/>
        public ServerSystemContext DefaultSystemContext => Server.DefaultSystemContext;

        /// <inheritdoc/>
        public bool IsRunning => Server.IsRunning;

        /// <inheritdoc/>
        public ServerState CurrentState => Server.CurrentState;

        /// <inheritdoc/>
        public ServerObjectState ServerObject => Server.ServerObject;

        /// <inheritdoc/>
        public IAddressSpaceDirectory AddressSpace => this;

        /// <inheritdoc/>
        public IServerServices Services => this;

        /// <inheritdoc/>
        public bool Auditing => Server.Auditing;

        /// <inheritdoc/>
        public ISystemContext DefaultAuditContext => Server.DefaultAuditContext;

        /// <inheritdoc/>
        public void ReportAuditEvent(ISystemContext context, AuditEventState e)
        {
            Server.ReportAuditEvent(context, e);
        }

        /// <inheritdoc/>
        public void ReportEvent(IFilterTarget e)
        {
            Server.ReportEvent(e);
        }

        /// <inheritdoc/>
        public void ReportEvent(ISystemContext context, IFilterTarget e)
        {
            Server.ReportEvent(context, e);
        }

        /// <inheritdoc/>
        public ValueTask ReportEventAsync(IFilterTarget e, CancellationToken cancellationToken = default)
        {
            return Server.ReportEventAsync(e, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask ReportEventAsync(
            ISystemContext context,
            IFilterTarget e,
            CancellationToken cancellationToken = default)
        {
            return Server.ReportEventAsync(context, e, cancellationToken);
        }

        /// <inheritdoc/>
        public IReadOnlyList<IAsyncNodeManager> Providers => Server.NodeManager.AsyncNodeManagers;

        /// <inheritdoc/>
        public IEnumerable<T> FindProviders<T>() where T : class
        {
            return Server.FindNodeManagers<T>();
        }

        /// <inheritdoc/>
        public ValueTask<(NodeHandle? handle, IAsyncNodeManager? owner)> ResolveAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.GetManagerHandleAsync(nodeId, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<NodeState?> FindNodeAsync(NodeId nodeId, CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.FindNodeInAddressSpaceAsync(nodeId, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask AddReferencesAsync(
            NodeId sourceId,
            IList<IReference> references,
            CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.AddReferencesAsync(sourceId, references, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask DeleteReferencesAsync(
            NodeId targetId,
            IList<IReference> references,
            CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.DeleteReferencesAsync(targetId, references, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask RemoveReferencesAsync(
            List<LocalReference> referencesToRemove,
            CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.RemoveReferencesAsync(referencesToRemove, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask RegisterNamespaceAsync(
            string namespaceUri,
            IAsyncNodeManager provider,
            CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.RegisterNamespaceManagerAsync(namespaceUri, provider, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<bool> UnregisterNamespaceAsync(
            string namespaceUri,
            IAsyncNodeManager provider,
            CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.UnregisterNamespaceManagerAsync(namespaceUri, provider, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<(ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> BrowseAsync(
            OperationContext context,
            ViewDescription view,
            uint maxReferencesPerNode,
            ArrayOf<BrowseDescription> nodesToBrowse,
            CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.BrowseAsync(
                context, view, maxReferencesPerNode, nodesToBrowse, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)> ReadAsync(
            OperationContext context,
            double maxAge,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<ReadValueId> nodesToRead,
            CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.ReadAsync(
                context, maxAge, timestampsToReturn, nodesToRead, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> WriteAsync(
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.WriteAsync(context, nodesToWrite, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<(ArrayOf<CallMethodResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> CallAsync(
            OperationContext context,
            ArrayOf<CallMethodRequest> methodsToCall,
            CancellationToken cancellationToken = default)
        {
            return Server.NodeManager.CallAsync(context, methodsToCall, cancellationToken);
        }

        /// <inheritdoc/>
        public IServerNodeManager ServerNodeManager => Server.ServerNodeManager;

        /// <inheritdoc/>
        public IServerDiagnostics Diagnostics => Server.Diagnostics;

        /// <inheritdoc/>
        public IServerCapabilitiesRegistry Capabilities => Server.Capabilities;

        /// <inheritdoc/>
        public IServerConfigurationService? ServerConfiguration => Server.ServerConfiguration;

        /// <inheritdoc/>
        public INamespaceMetadataService? NamespaceMetadata => Server.NamespaceMetadata;

        /// <inheritdoc/>
        public IRoleManager RoleManager => Server.RoleManager;

        /// <inheritdoc/>
        public IServerIdentityRegistry IdentityRegistry => Server.IdentityRegistry;

        /// <inheritdoc/>
        public UserManagement.IUserManagement? UserManagement => Server.UserManagement;

        /// <inheritdoc/>
        public AggregateManager AggregateManager => Server.AggregateManager;

        /// <inheritdoc/>
        public ResourceManager ResourceManager => Server.ResourceManager;

        /// <inheritdoc/>
        public ISessionManager SessionManager => Server.SessionManager;

        /// <inheritdoc/>
        public T? GetService<T>() where T : class
        {
            // capability interfaces the server object implements (historian and alias
            // name registries, the clock, ...), never the server interfaces themselves.
            if (!typeof(T).IsInterface ||
                typeof(T).IsAssignableFrom(typeof(IServerInternal)))
            {
                return null;
            }
            return Server as T;
        }
    }
}
