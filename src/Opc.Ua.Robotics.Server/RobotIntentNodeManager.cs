// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Robotics.Server.Builders;
using Opc.Ua.Robotics.Server.Hosting;
using Opc.Ua.RobotIntent;
using Opc.Ua.RobotIntent.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua.Robotics.Server
{
    /// <summary>
    /// Standalone node manager for OPC UA Robot Intent.
    /// </summary>
    public sealed class RobotIntentNodeManager :
        FluentNodeManagerBase,
        INodeIdFactory,
        IAsyncDisposable,
        IConformanceContributor
    {
        /// <summary>
        /// Creates a standalone Robot Intent node manager.
        /// </summary>
        public RobotIntentNodeManager(INodeProviderContext server, ApplicationConfiguration configuration)
            : this(
                server,
                configuration,
                new IRobotIntentModelProvider[] { new RobotIntentModelProvider() },
                new RobotIntentServerOptions())
        {
        }

        /// <summary>
        /// Creates a standalone Robot Intent node manager with explicit services.
        /// </summary>
        public RobotIntentNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            ArrayOf<IRobotIntentModelProvider> providers,
            RobotIntentServerOptions options,
            IRobotIntentPostSetupRunner? runner = null,
            IServiceProvider? services = null)
            : base(
                server,
                configuration,
                server.Telemetry.CreateLogger<RobotIntentNodeManager>(),
                GetNamespaceUris(providers, options))
        {
            m_providers = NormalizeProviders(providers);
            m_options = options ?? throw new ArgumentNullException(nameof(options));
            m_options.Validate();
            m_runner = runner;
            m_services = services;

            // mint into the server's own instance namespace. It is listed
            // after the model namespaces, which belong to the loaded
            // NodeSets and whose identifiers are not ours to hand out.
            NodeIdFactory = NodeIdFactory.WithDefaultNamespaceIndex(
                GetInstanceNamespaceIndex(SystemContext));
            RegisterEncodeables(SystemContext);
        }

        /// <summary>
        /// Gets the Robot Intent root object.
        /// </summary>
        public RobotIntentRootState Root => m_root ??
            throw ServiceResultException.Create(
                StatusCodes.BadConfigurationError,
                "The Robot Intent address space is not available yet.");

        /// <summary>
        /// Gets the execution hosts started for the controllers owned by this node manager.
        /// </summary>
        public ArrayOf<IntentControllerHost> IntentControllerHosts
        {
            get
            {
                lock (m_hostsLock)
                {
                    return m_hosts.ToArray().ToArrayOf();
                }
            }
        }

        /// <inheritdoc/>
        public ArrayOf<QualifiedName> ConformanceUnits => [];

        /// <inheritdoc/>
        public ArrayOf<string> ServerProfiles => ComputeServerProfileArrayEntries();

        /// <inheritdoc/>
        public override bool AllowNodeManagement => true;

        internal bool BaseDisposeStarted => Volatile.Read(ref m_baseDisposeStarted) != 0;

        /// <inheritdoc/>
        public override ValueTask<ServiceResult> DeleteNodeAsync(
            OperationContext context,
            DeleteNodesItem item,
            CancellationToken cancellationToken = default)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            return ExecuteNodeManagerOperationAsync<ServiceResult>(async ct =>
            {
                if (item == null)
                {
                    return StatusCodes.BadNothingToDo;
                }
                NodeState? target = Find(item.NodeId);
                if (target == null)
                {
                    return StatusCodes.BadNodeIdUnknown;
                }
                // The dispatcher validates access restrictions and DeleteNode. Also
                // check the role here for callers invoking the owner directly.
                if (context.SessionId.IsNull ||
                    target is not ProgramStateMachineState invocation ||
                    invocation.Parent is not FolderState folder)
                {
                    return StatusCodes.BadUserAccessDenied;
                }
                ServiceResult permission = await ValidateRolePermissionsAsync(
                    context, item.NodeId, PermissionType.DeleteNode, ct).ConfigureAwait(false);
                if (ServiceResult.IsBad(permission))
                {
                    return permission;
                }
                ArrayOf<IntentControllerHost> hosts = IntentControllerHosts;
                for (int ii = 0; ii < hosts.Count; ii++)
                {
                    IntentControllerHost host = hosts[ii];
                    if (ReferenceEquals(folder, host.Controller.Intents) ||
                        ReferenceEquals(folder, host.Controller.Missions))
                    {
                        return await host.DeleteInvocationAsync(invocation, ct).ConfigureAwait(false);
                    }
                }
                return StatusCodes.BadUserAccessDenied;
            }, cancellationToken);
        }

        /// <inheritdoc/>
        public override ValueTask<(ServiceResult result, NodeId addedNodeId)> AddNodeAsync(
            OperationContext context,
            AddNodesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<(ServiceResult, NodeId)>(
                (new ServiceResult(StatusCodes.BadUserAccessDenied), NodeId.Null));
        }

        /// <inheritdoc/>
        public override ValueTask<ServiceResult> AddReferenceAsync(
            OperationContext context,
            AddReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied));
        }

        /// <inheritdoc/>
        public override ValueTask<ServiceResult> DeleteReferenceAsync(
            OperationContext context,
            DeleteReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied));
        }

        /// <summary>
        /// Creates a direct build context for non-DI configuration.
        /// </summary>
        public IRobotIntentBuildContext CreateRobotIntentBuildContext(
            CancellationToken cancellationToken = default)
        {
            return new RobotIntentBuildContext(
                this,
                Root,
                m_options,
                cancellationToken,
                RobotIntentBuildServiceProvider.RequireExecutor(m_services));
        }

        /// <summary>
        /// Creates a direct build context for non-DI configuration with an explicit executor.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="executor"/> compares equal to <see langword="null"/>.
        /// </exception>
        public IRobotIntentBuildContext CreateRobotIntentBuildContext(
            IIntentExecutor executor,
            CancellationToken cancellationToken = default)
        {
            if (executor == null)
            {
                throw new ArgumentNullException(nameof(executor));
            }
            return new RobotIntentBuildContext(
                this,
                Root,
                m_options,
                cancellationToken,
                RobotIntentBuildServiceProvider.ForExecutor(executor, m_services));
        }

        /// <summary>
        /// Gets the execution host for a controller node.
        /// </summary>
        public IntentControllerHost GetIntentControllerHost(NodeId controllerNodeId)
        {
            if (controllerNodeId.IsNull)
            {
                throw new ArgumentException("A non-null controller NodeId is required.", nameof(controllerNodeId));
            }
            lock (m_hostsLock)
            {
                for (int ii = 0; ii < m_hosts.Count; ii++)
                {
                    if (m_hosts[ii].Controller.NodeId == controllerNodeId)
                    {
                        return m_hosts[ii];
                    }
                }
            }
            throw ServiceResultException.Create(
                StatusCodes.BadNodeIdUnknown,
                "No Robot Intent execution host is registered for controller '{0}'.",
                controllerNodeId);
        }

        /// <summary>
        /// Starts execution hosts after the server runtime has created the SessionManager.
        /// </summary>
        public void StartIntentControllerHosts()
        {
            var pending = new List<IntentControllerHost>();
            bool sessionManagerAvailable = SystemContext.Server.SessionManager != null;
            lock (m_hostsLock)
            {
                for (int ii = 0; ii < m_hosts.Count; ii++)
                {
                    if (m_startedHosts.Add(m_hosts[ii]) || sessionManagerAvailable)
                    {
                        pending.Add(m_hosts[ii]);
                    }
                }
            }
            for (int ii = 0; ii < pending.Count; ii++)
            {
                pending[ii].Start(SystemContext);
            }
        }

        /// <summary>
        /// Waits for every execution host and base node-manager cleanup to complete.
        /// </summary>
        /// <remarks>
        /// A host's bounded shutdown timeout may defer its cleanup, but does not complete this
        /// node-manager operation. Concurrent calls join the same result, including cleanup
        /// started by synchronous disposal.
        /// </remarks>
        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref m_disposalStarted, 1, 0) == 0)
            {
                try
                {
                    ArrayOf<IntentControllerHost> deferredHosts = await DisposeHostsAsync().ConfigureAwait(false);
                    await DisposeBaseWhenHostsCompleteAsync(deferredHosts).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_hostDisposalCompleted.TrySetException(ex);
                    m_logger.NodeManagerDisposalFailed(ex);
                }
            }
            await m_hostDisposalCompleted.Task.ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        /// <inheritdoc/>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            definition
                .AddNodes(CreatePredefinedNodes)
                .Configure(ConfigureRobotIntentAsync)
                .OnActivated(StartRobotIntentAsync);
        }

        private async ValueTask ConfigureRobotIntentAsync(
            AddressSpaceActivationContext activation,
            CancellationToken cancellationToken)
        {
            RegisterEncodeables(SystemContext);
            m_root = await GetOrCreateRootAsync(cancellationToken).ConfigureAwait(false);
            if (m_runner != null)
            {
                await m_runner.RunAsync(this, m_root, m_options, cancellationToken).ConfigureAwait(false);
            }
        }

        private ValueTask StartRobotIntentAsync(
            AddressSpaceActivationContext activation,
            CancellationToken cancellationToken)
        {
            StartIntentControllerHosts();
            PublishServerProfiles();
            m_logger.NodeManagerReady();
            return default;
        }

        private NodeStateCollection CreatePredefinedNodes(ISystemContext context)
        {
            var nodes = new NodeStateCollection();
            for (int ii = 0; ii < m_providers.Count; ii++)
            {
                m_providers[ii].AddPredefinedNodes(nodes, context);
            }
            return nodes;
        }

        /// <inheritdoc/>
        [SuppressMessage(
            "Usage",
            "CA2215:Dispose methods should call base class dispose",
            Justification = DeferredBaseDisposeJustification)]
        protected override void Dispose(bool disposing)
        {
            if (!disposing)
            {
                DisposeBase(disposing: false);
                return;
            }
            if (Interlocked.CompareExchange(ref m_disposalStarted, 1, 0) != 0)
            {
                return;
            }
            try
            {
                ArrayOf<IntentControllerHost> deferredHosts = DisposeHosts();
                if (deferredHosts.Count == 0)
                {
                    DisposeBase(disposing: true);
                }
                // Asynchronous callers join the published completion without blocking this compatibility entry point.
                _ = DisposeBaseWhenHostsCompleteAsync(deferredHosts);
            }
            catch (Exception ex)
            {
                m_hostDisposalCompleted.TrySetException(ex);
                throw;
            }
        }

        internal void RegisterIntentControllerHost(IntentControllerHost host)
        {
            if (host == null)
            {
                throw new ArgumentNullException(nameof(host));
            }
            lock (m_hostsLock)
            {
                m_hosts.Add(host);
            }
            PublishServerProfiles();
        }

        /// <summary>
        /// Deduplicates family provider instances and applies deterministic loading order.
        /// </summary>
        internal static ArrayOf<IRobotIntentModelProvider> NormalizeProviders(
            ArrayOf<IRobotIntentModelProvider> providers)
        {
            if (providers.IsNull || providers.Count == 0)
            {
                return new IRobotIntentModelProvider[] { new RobotIntentModelProvider() };
            }
            var sorted = new List<(IRobotIntentModelProvider Provider, int Index)>();
            for (int ii = 0; ii < providers.Count; ii++)
            {
                IRobotIntentModelProvider provider = providers[ii];
                if (!sorted.Exists(entry => ReferenceEquals(entry.Provider, provider)))
                {
                    sorted.Add((provider, ii));
                }
            }
            sorted.Sort(static (left, right) =>
            {
                int result = left.Provider.Order.CompareTo(right.Provider.Order);
                if (result == 0)
                {
                    result = string.CompareOrdinal(left.Provider.GetType().FullName, right.Provider.GetType().FullName);
                }
                return result != 0 ? result : left.Index.CompareTo(right.Index);
            });
            var normalized = new IRobotIntentModelProvider[sorted.Count];
            for (int ii = 0; ii < sorted.Count; ii++)
            {
                normalized[ii] = sorted[ii].Provider;
            }
            return normalized;
        }

        internal static string[] GetNamespaceUris(
            ArrayOf<IRobotIntentModelProvider> providers,
            RobotIntentServerOptions options)
        {
            options ??= new RobotIntentServerOptions();
            options.Validate();
            var uris = new List<string>();
            ArrayOf<IRobotIntentModelProvider> normalized = NormalizeProviders(providers);
            for (int ii = 0; ii < normalized.Count; ii++)
            {
                ArrayOf<string> providerUris = normalized[ii].NamespaceUris;
                for (int jj = 0; jj < providerUris.Count; jj++)
                {
                    if (!uris.Contains(providerUris[jj]))
                    {
                        uris.Add(providerUris[jj]);
                    }
                }
            }
            if (!uris.Contains(options.InstanceNamespaceUri))
            {
                uris.Add(options.InstanceNamespaceUri);
            }
            return [.. uris];
        }

        private static void RegisterEncodeables(ServerSystemContext context)
        {
            var probe = new Pose3DDataType();
            if (!context.EncodeableFactory.TryGetEncodeableType(probe.BinaryEncodingId, out _))
            {
                context.EncodeableFactory.Builder.AddOpcUaRobotIntent().Commit();
            }
        }

        private async ValueTask<RobotIntentRootState> GetOrCreateRootAsync(
            CancellationToken cancellationToken)
        {
            NodeId robotIntentRootId = ExpandedNodeId.ToNodeId(
                global::Opc.Ua.RobotIntent.ObjectIds.RobotIntent,
                SystemContext.NamespaceUris);
            if (FindPredefinedNode<RobotIntentRootState>(robotIntentRootId) is RobotIntentRootState root)
            {
                await EnsureRootChildrenAsync(root, cancellationToken).ConfigureAwait(false);
                return root;
            }

            root = CreateRoot();
            await AddressSpace.AddNodeAsync(root, cancellationToken).ConfigureAwait(false);
            await AddressSpace.AddReferenceAsync(
                global::Opc.Ua.ObjectIds.Server,
                global::Opc.Ua.ReferenceTypeIds.HasComponent,
                false,
                root.NodeId,
                cancellationToken).ConfigureAwait(false);
            return root;
        }

        private async ValueTask EnsureRootChildrenAsync(
            RobotIntentRootState root,
            CancellationToken cancellationToken)
        {
            root.CreateOrReplaceControllers(SystemContext, null);
            root.CreateOrReplaceSpecificationVersion(SystemContext, null);
            root.SpecificationVersion!.Value = kSpecificationVersion;
            if (FindPredefinedNode<NodeState>(root.Controllers!.NodeId) == null)
            {
                await AddressSpace.AddNodeAsync(root.Controllers, cancellationToken).ConfigureAwait(false);
            }
            if (FindPredefinedNode<NodeState>(root.SpecificationVersion.NodeId) == null)
            {
                await AddressSpace.AddNodeAsync(root.SpecificationVersion, cancellationToken).ConfigureAwait(false);
            }
        }

        private RobotIntentRootState CreateRoot()
        {
            var browseName = new QualifiedName("RobotIntent", GetInstanceNamespaceIndex(SystemContext));
            RobotIntentRootState root = global::Opc.Ua.RobotIntent.OpcUaRobotIntentExtensions
                .CreateInstanceOfRobotIntentRootType(
                    SystemContext,
                    Context.ServerObject,
                    browseName);
            root.ReferenceTypeId = global::Opc.Ua.ReferenceTypeIds.HasComponent;
            root.CreateOrReplaceControllers(SystemContext, null);
            root.CreateOrReplaceSpecificationVersion(SystemContext, null);
            root.SpecificationVersion!.Value = kSpecificationVersion;
            root.AddReference(global::Opc.Ua.ReferenceTypeIds.HasComponent, true, global::Opc.Ua.ObjectIds.Server);
            return root;
        }

        private ushort GetInstanceNamespaceIndex(ServerSystemContext context)
        {
            return (ushort)context.NamespaceUris.GetIndex(m_options.InstanceNamespaceUri);
        }

        private ArrayOf<IntentControllerHost> DisposeHosts()
        {
            ArrayOf<IntentControllerHost> hosts = TakeHosts();
            var deferredHosts = new List<IntentControllerHost>();
            for (int ii = 0; ii < hosts.Count; ii++)
            {
                hosts[ii].Dispose();
                if (hosts[ii].IsShutdownDeferred)
                {
                    deferredHosts.Add(hosts[ii]);
                }
            }
            return deferredHosts.ToArray().ToArrayOf();
        }

        private async ValueTask<ArrayOf<IntentControllerHost>> DisposeHostsAsync()
        {
            ArrayOf<IntentControllerHost> hosts = TakeHosts();
            var deferredHosts = new List<IntentControllerHost>();
            for (int ii = 0; ii < hosts.Count; ii++)
            {
                await hosts[ii].DisposeAsync().ConfigureAwait(false);
                if (hosts[ii].IsShutdownDeferred)
                {
                    deferredHosts.Add(hosts[ii]);
                }
            }
            return deferredHosts.ToArray().ToArrayOf();
        }

        /// <summary>
        /// Drains deferred hosts and starts base cleanup, publishing completion or a logged failure to every disposer.
        /// </summary>
        private async Task DisposeBaseWhenHostsCompleteAsync(ArrayOf<IntentControllerHost> deferredHosts)
        {
            try
            {
                while (!AllResourcesDisposed(deferredHosts))
                {
                    await Task.Delay(50).ConfigureAwait(false);
                }
                DisposeBase(disposing: true);
                m_hostDisposalCompleted.TrySetResult(true);
            }
            catch (Exception ex)
            {
                m_hostDisposalCompleted.TrySetException(ex);
                m_logger.NodeManagerDisposalFailed(ex);
            }
        }

        private static bool AllResourcesDisposed(ArrayOf<IntentControllerHost> hosts)
        {
            for (int ii = 0; ii < hosts.Count; ii++)
            {
                if (!hosts[ii].ResourcesDisposed)
                {
                    return false;
                }
            }
            return true;
        }

        private void DisposeBase(bool disposing)
        {
            if (Interlocked.Exchange(ref m_baseDisposeStarted, 1) == 0)
            {
                base.Dispose(disposing);
            }
        }

        private ArrayOf<IntentControllerHost> TakeHosts()
        {
            lock (m_hostsLock)
            {
                ArrayOf<IntentControllerHost> hosts = m_hosts.ToArray().ToArrayOf();
                m_hosts.Clear();
                m_startedHosts.Clear();
                return hosts;
            }
        }

        private ArrayOf<string> ComputeServerProfileArrayEntries()
        {
            var profiles = new List<string>();
            var facetNames = new List<string>();
            var seenFacetNames = new HashSet<string>(StringComparer.Ordinal);
            ArrayOf<IntentControllerHost> hosts = IntentControllerHosts;
            for (int ii = 0; ii < hosts.Count; ii++)
            {
                ArrayOf<string> facets = RobotIntentFacetCalculator.Compute(hosts[ii].Controller);
                for (int jj = 0; jj < facets.Count; jj++)
                {
                    if (!string.IsNullOrEmpty(facets[jj]) && seenFacetNames.Add(facets[jj]))
                    {
                        facetNames.Add(facets[jj]);
                    }
                }
                AddProfileIfSatisfied(
                    profiles,
                    facets,
                    RobotIntentConformanceUris.Profiles.Motion,
                    RobotIntentConformanceUris.FacetNames.Base,
                    RobotIntentConformanceUris.FacetNames.MotionJoint,
                    RobotIntentConformanceUris.FacetNames.MotionLinear,
                    RobotIntentConformanceUris.FacetNames.Description,
                    RobotIntentConformanceUris.FacetNames.Safety);
                AddProfileIfSatisfied(
                    profiles,
                    facets,
                    RobotIntentConformanceUris.Profiles.Handling,
                    RobotIntentConformanceUris.FacetNames.Base,
                    RobotIntentConformanceUris.FacetNames.MotionJoint,
                    RobotIntentConformanceUris.FacetNames.MotionLinear,
                    RobotIntentConformanceUris.FacetNames.Description,
                    RobotIntentConformanceUris.FacetNames.Safety,
                    RobotIntentConformanceUris.FacetNames.MotionCircular,
                    RobotIntentConformanceUris.FacetNames.Grasp,
                    RobotIntentConformanceUris.FacetNames.PickPlace,
                    RobotIntentConformanceUris.FacetNames.ToolChange,
                    RobotIntentConformanceUris.FacetNames.Output,
                    RobotIntentConformanceUris.FacetNames.Queue);
                AddProfileIfSatisfied(
                    profiles,
                    facets,
                    RobotIntentConformanceUris.Profiles.Path,
                    RobotIntentConformanceUris.FacetNames.Base,
                    RobotIntentConformanceUris.FacetNames.MotionJoint,
                    RobotIntentConformanceUris.FacetNames.MotionLinear,
                    RobotIntentConformanceUris.FacetNames.Description,
                    RobotIntentConformanceUris.FacetNames.Safety,
                    RobotIntentConformanceUris.FacetNames.Trajectory,
                    RobotIntentConformanceUris.FacetNames.Path,
                    RobotIntentConformanceUris.FacetNames.Blending);
                AddProfileIfSatisfied(
                    profiles,
                    facets,
                    RobotIntentConformanceUris.Profiles.Mission,
                    RobotIntentConformanceUris.FacetNames.Base,
                    RobotIntentConformanceUris.FacetNames.MotionJoint,
                    RobotIntentConformanceUris.FacetNames.MotionLinear,
                    RobotIntentConformanceUris.FacetNames.Description,
                    RobotIntentConformanceUris.FacetNames.Safety,
                    RobotIntentConformanceUris.FacetNames.Mission,
                    RobotIntentConformanceUris.FacetNames.Program,
                    RobotIntentConformanceUris.FacetNames.Wait,
                    RobotIntentConformanceUris.FacetNames.Pause,
                    RobotIntentConformanceUris.FacetNames.Retry);
            }
            var entries = new List<string>(profiles);
            for (int ii = 0; ii < facetNames.Count; ii++)
            {
                AddFacetUriIfClaimed(entries, facetNames[ii]);
            }
            return entries.ToArrayOf();
        }

        private static void AddProfileIfSatisfied(
            List<string> profiles,
            ArrayOf<string> facets,
            string profileUri,
            params string[] requiredFacets)
        {
            if (profiles.Contains(profileUri))
            {
                return;
            }
            for (int ii = 0; ii < requiredFacets.Length; ii++)
            {
                if (!facets.Contains(requiredFacets[ii]))
                {
                    return;
                }
            }
            profiles.Add(profileUri);
        }

        private static void AddFacetUriIfClaimed(
            List<string> entries,
            string facetName)
        {
            if (RobotIntentConformanceUris.TryGetFacetUri(facetName, out string facetUri) &&
                !entries.Contains(facetUri))
            {
                entries.Add(facetUri);
            }
        }

        private void PublishServerProfiles()
        {
            ServerObjectState? serverObject = Context.ServerObject;
            BaseVariableState? profileArray = serverObject?.ServerCapabilities?.ServerProfileArray;
            if (profileArray == null)
            {
                return;
            }
            ArrayOf<string> profiles = ServerProfiles;
            var merged = new List<string>();
            if (profileArray.Value.TryGetValue(out ArrayOf<string> existing))
            {
                for (int ii = 0; ii < existing.Count; ii++)
                {
                    if (!string.IsNullOrEmpty(existing[ii]) && !merged.Contains(existing[ii]))
                    {
                        merged.Add(existing[ii]);
                    }
                }
            }
            for (int ii = 0; ii < profiles.Count; ii++)
            {
                if (!string.IsNullOrEmpty(profiles[ii]) && !merged.Contains(profiles[ii]))
                {
                    merged.Add(profiles[ii]);
                }
            }
            profileArray.Value = Variant.From(merged.ToArrayOf());
            profileArray.ClearChangeMasks(SystemContext, false);
        }

        private readonly ArrayOf<IRobotIntentModelProvider> m_providers;
        private readonly RobotIntentServerOptions m_options;
        private readonly IRobotIntentPostSetupRunner? m_runner;
        private readonly IServiceProvider? m_services;
        private readonly Lock m_hostsLock = new();
        private readonly List<IntentControllerHost> m_hosts = [];
        private readonly HashSet<IntentControllerHost> m_startedHosts = [];

        private const string DeferredBaseDisposeJustification =
            "Deferred host shutdown must postpone base teardown; TODO: remove when CA2215 models async handoff.";

        /// <summary>
        /// Completes when all deferred hosts are drained and base cleanup has been initiated.
        /// </summary>
        private readonly TaskCompletionSource<bool> m_hostDisposalCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Claims host-list detachment and cleanup once across synchronous and asynchronous entry points.
        /// </summary>
        private int m_disposalStarted;

        private int m_baseDisposeStarted;
        private const string kSpecificationVersion = "0.4.0";
        private RobotIntentRootState? m_root;
    }

    /// <summary>
    /// Source-generated diagnostics for Robot Intent node-manager startup and cleanup.
    /// </summary>
    internal static partial class RobotIntentNodeManagerLog
    {
        [LoggerMessage(
            EventId = RobotIntentServerEventIds.NodeManagerReady,
            Level = LogLevel.Information,
            Message = "Robot Intent node manager loaded the Robot Intent model.")]
        public static partial void NodeManagerReady(this ILogger logger);

        /// <summary>
        /// Reports a disposal failure retained for asynchronous callers, including deferred synchronous cleanup.
        /// </summary>
        [LoggerMessage(
            EventId = RobotIntentServerEventIds.NodeManagerDisposalFailed,
            Level = LogLevel.Error,
            Message = "Robot Intent node-manager cleanup failed.")]
        public static partial void NodeManagerDisposalFailed(this ILogger logger, Exception exception);
    }
}
