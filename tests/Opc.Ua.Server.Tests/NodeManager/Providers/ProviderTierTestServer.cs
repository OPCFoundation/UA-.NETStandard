// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Historian.InMemory;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// A reference server that hosts fluent managers built from a fluent callback and from a
    /// definition, and a raw provider; the manager built from a definition and the raw provider
    /// serve the same tree (Plant / Line / Station / Speed) in their own namespaces.
    /// </summary>
    public sealed class ProviderTierTestServer : ReferenceServer
    {
        public const string CallbackNamespaceUri = "urn:opcfoundation.org:tests:providers:callback";
        public const string InMemoryNamespaceUri = "urn:opcfoundation.org:tests:providers:inmemory";
        public const string RawNamespaceUri = "urn:opcfoundation.org:tests:providers:raw";
        public const string ReadOnlyNamespaceUri = "urn:opcfoundation.org:tests:providers:readonly";

        public ProviderTierTestServer(ITelemetryContext telemetry)
            : base(telemetry)
        {
            AddNodeManager(new FluentNodeManagerFactory(CallbackNamespaceUri, BuildMachine));

            AddNodeManager(new CapturingFactory(this, new FluentNodeManagerFactory(
                definition => definition
                    .AddNodes(context => CreateTree(context))
                    .ConfigureFluent(nodes => nodes.AddFolder("Authored"))
                    .Observe(Observer)
                    .UseHistorian(Historian)
                    .ValidateMonitoringFilter(RefuseTimestampTrigger)
                    .OnServerReady(RecordReady),
                InMemoryNamespaceUri)));

            AddNodeManager(NodeProviders.CreateFactory(
                (context, configuration) => RawProvider = new DictionaryNodeProvider(RawNamespaceUri),
                RawNamespaceUri));

            AddNodeManager(NodeProviders.CreateFactory(
                (context, configuration) => ReadOnlyProvider =
                    new ReadOnlyNodeProvider(new DictionaryNodeProvider(ReadOnlyNamespaceUri)),
                ReadOnlyNamespaceUri));

            AddNodeManager(NodeProviders.CreateFactory(
                (context, configuration) => PushingProvider,
                PushingNodeProvider.NamespaceUri));
        }

        /// <summary>The calls of the Reset method.</summary>
        public int ResetCalls => Volatile.Read(ref m_resetCalls);

        /// <summary>The NodeIds of the nodes the fluent callback created, by name.</summary>
        public ConcurrentDictionary<string, NodeId> CallbackIds { get; } = new();

        /// <summary>The observer of the in-memory manager.</summary>
        public CountingObserver Observer { get; } = new();

        /// <summary>The historian of the in-memory manager.</summary>
        public InMemoryHistorianProvider Historian { get; } = new();

        /// <summary>The number of times the in-memory manager was told that the server is ready.</summary>
        public int ReadyCalls => Volatile.Read(ref m_readyCalls);

        /// <summary>The raw provider that reports values to its monitored items.</summary>
        public PushingNodeProvider PushingProvider { get; } = new();

        /// <summary>The raw provider without any capability.</summary>
        public ReadOnlyNodeProvider ReadOnlyProvider { get; private set; } = null!;

        /// <summary>The in-memory manager.</summary>
        public AsyncCustomNodeManager InMemory { get; private set; } = null!;

        /// <summary>The raw provider.</summary>
        public DictionaryNodeProvider RawProvider { get; private set; } = null!;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                Historian.Dispose();
            }
        }

        private static ValueTask<StatusCode> RefuseTimestampTrigger(
            ServerSystemContext context,
            NodeHandle handle,
            uint attributeId,
            ExtensionObject filter,
            CancellationToken cancellationToken)
        {
            return new ValueTask<StatusCode>(
                filter.TryGetValue(out DataChangeFilter? change) &&
                change!.Trigger == DataChangeTrigger.StatusValueTimestamp
                    ? StatusCodes.BadFilterNotAllowed
                    : StatusCodes.Good);
        }

        private ValueTask RecordReady(AddressSpaceActivationContext activation, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref m_readyCalls);
            return default;
        }

        private void BuildMachine(INodeManagerBuilder nodes)
        {
            NodeId machine = nodes.AddFolder("Machine").Node.NodeId;
            IVariableBuilder<double> temperature = nodes.AddVariable<double>("Temperature", machine);
            temperature.Node.Value = 21.5;
            IVariableBuilder<double> setpoint = nodes.AddVariable<double>("Setpoint", machine);
            setpoint.Writable();
            setpoint.Node.Value = 20.0;
            IVariableBuilder<int> counter = nodes.AddVariable<int>("Counter", machine);
            counter.OnRead(ReadCounterAsync);
            INodeBuilder<MethodState> add = nodes.AddMethod("Add", machine)
                .AddInputArguments(CreateArgument("A"), CreateArgument("B"));
            add.AddOutputArguments(CreateArgument("Sum"));
            add.OnCall(AddAsync);
            INodeBuilder<MethodState> reset = nodes.AddMethod("Reset", machine);
            reset.OnCall((context, call) =>
            {
                Interlocked.Increment(ref m_resetCalls);
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            });

            CallbackIds["Machine"] = machine;
            CallbackIds["Temperature"] = temperature.Node.NodeId;
            CallbackIds["Setpoint"] = setpoint.Node.NodeId;
            CallbackIds["Counter"] = counter.Node.NodeId;
            CallbackIds["Add"] = add.Node.NodeId;
            CallbackIds["Reset"] = reset.Node.NodeId;
        }

        private ValueTask<ValueReadResult> ReadCounterAsync(
            NodeCallbackContext context,
            BaseVariableState variable,
            ValueReadRequest request)
        {
            return new ValueTask<ValueReadResult>(
                new ValueReadResult(Variant.From(Interlocked.Increment(ref m_counterReads))));
        }

        private static ValueTask<ServiceResult> AddAsync(NodeCallbackContext context, MethodCall call)
        {
            if (!call.InputArguments[0].TryGetValue(out int a) || !call.InputArguments[1].TryGetValue(out int b))
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadInvalidArgument));
            }
            call.OutputArguments[0] = Variant.From(a + b);
            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        private static Argument CreateArgument(string name)
        {
            return new Argument { Name = name, DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar };
        }

        private NodeStateCollection CreateTree(ISystemContext context)
        {
            ushort ns = (ushort)context.NamespaceUris.GetIndexOrAppend(InMemoryNamespaceUri);
            var plant = new FolderState(null)
            {
                NodeId = new NodeId("Plant", ns),
                BrowseName = new QualifiedName("Plant", ns),
                DisplayName = new LocalizedText("Plant"),
                TypeDefinitionId = ObjectTypeIds.FolderType
            };
            plant.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
            var line = new FolderState(plant)
            {
                NodeId = new NodeId("Plant.Line", ns),
                BrowseName = new QualifiedName("Line", ns),
                DisplayName = new LocalizedText("Line"),
                TypeDefinitionId = ObjectTypeIds.FolderType,
                ReferenceTypeId = ReferenceTypeIds.Organizes
            };
            plant.AddChild(line);
            var station = new BaseObjectState(line)
            {
                NodeId = new NodeId("Plant.Line.Station", ns),
                BrowseName = new QualifiedName("Station", ns),
                DisplayName = new LocalizedText("Station"),
                TypeDefinitionId = ObjectTypeIds.BaseObjectType,
                ReferenceTypeId = ReferenceTypeIds.Organizes
            };
            line.AddChild(station);
            var speed = new BaseDataVariableState(station)
            {
                NodeId = new NodeId("Plant.Line.Station.Speed", ns),
                BrowseName = new QualifiedName("Speed", ns),
                DisplayName = new LocalizedText("Speed"),
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                DataType = DataTypeIds.Double,
                ValueRank = ValueRanks.Scalar,
                Value = Variant.From(42.0),
                StatusCode = StatusCodes.Good,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead
            };
            station.AddChild(speed);
            // hidden from everybody but the security administrator, in this tier and in the raw tier.
            line.AddChild(new BaseObjectState(line)
            {
                NodeId = new NodeId("Plant.Line.Secret", ns),
                BrowseName = new QualifiedName("Secret", ns),
                DisplayName = new LocalizedText("Secret"),
                TypeDefinitionId = ObjectTypeIds.BaseObjectType,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                RolePermissions = DictionaryNodeProvider.SecretPermissions
            });
            var history = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("History", ns),
                BrowseName = new QualifiedName("History", ns),
                DisplayName = new LocalizedText("History"),
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                DataType = DataTypeIds.Double,
                ValueRank = ValueRanks.Scalar,
                Value = Variant.From(1.0),
                Historizing = true,
                AccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead,
                UserAccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead
            };
            Historian.TryRegister(history.NodeId);
            return [plant, history];
        }

        private sealed class CapturingFactory(ProviderTierTestServer owner, IAsyncNodeManagerFactory inner)
            : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => inner.NamespacesUris;

            public async ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                IAsyncNodeManager manager = await inner.CreateAsync(server, configuration, cancellationToken)
                    .ConfigureAwait(false);
                owner.InMemory = (AsyncCustomNodeManager)manager;
                return manager;
            }
        }

        private int m_resetCalls;
        private int m_readyCalls;
        private int m_counterReads;
    }

    /// <summary>
    /// Counts the events an in-memory manager reports to its observers.
    /// </summary>
    public sealed class CountingObserver : NodeManagerObserver
    {
        public int Created => Volatile.Read(ref m_created);

        public int Deleted => Volatile.Read(ref m_deleted);

        public int Modified => Volatile.Read(ref m_modified);

        public int SessionsClosing => Volatile.Read(ref m_sessionsClosing);

        public int Attached => Volatile.Read(ref m_attached);

        public int Detached => Volatile.Read(ref m_detached);

        public (MonitoringMode Previous, MonitoringMode Current) LastModeChange { get; private set; }

        public override ValueTask OnMonitoredItemModifiedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref m_modified);
            return default;
        }

        public override ValueTask OnMonitoringModeChangedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode previousMode,
            MonitoringMode monitoringMode,
            CancellationToken cancellationToken)
        {
            LastModeChange = (previousMode, monitoringMode);
            return default;
        }

        public override ValueTask OnSessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref m_sessionsClosing);
            return default;
        }

        public override void OnMonitoredItemCreated(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            Interlocked.Increment(ref m_created);
        }

        public override ValueTask OnMonitoredItemDeletedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref m_deleted);
            return default;
        }

        public override ValueTask OnMonitoredItemAttachedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref m_attached);
            return default;
        }

        public override ValueTask OnMonitoredItemDetachedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref m_detached);
            return default;
        }

        private int m_attached;
        private int m_detached;
        private int m_created;
        private int m_deleted;
        private int m_modified;
        private int m_sessionsClosing;
    }

    /// <summary>
    /// A raw provider whose nodes live in a dictionary: the same tree as the in-memory
    /// manager, plus references other providers publish at runtime.
    /// </summary>
    public sealed class DictionaryNodeProvider :
        IWritableNodeProvider,
        ICallableNodeProvider,
        IExternalReferenceTarget
    {
        /// <summary>Only the security administrator may see the node.</summary>
        public static ArrayOf<RolePermissionType> SecretPermissions { get; } =
        [
            new RolePermissionType
            {
                RoleId = ObjectIds.WellKnownRole_SecurityAdmin,
                Permissions = (uint)PermissionType.Browse
            }
        ];

        public DictionaryNodeProvider(string namespaceUri)
        {
            m_namespaceUri = namespaceUri;
        }

        public ArrayOf<string> NamespaceUris => [m_namespaceUri];

        /// <summary>The context the host passed to <see cref="StartAsync"/>.</summary>
        public INodeProviderContext Context { get; private set; } = null!;

        /// <summary>
        /// The attributes the provider returns for every node itself, whoever the user is; the host
        /// answers the others.
        /// </summary>
        public ConcurrentDictionary<uint, Variant> OwnAttributes { get; } = new();

        /// <summary>
        /// The attributes the provider answers with a bad status in the value instead of an error.
        /// </summary>
        public ConcurrentDictionary<uint, StatusCode> AttributeStatuses { get; } = new();

        /// <summary>The results of the reads of values, by path; the others are good.</summary>
        public ConcurrentDictionary<string, ServiceResult> ReadResults { get; } = new();

        /// <summary>
        /// The path of the only node the provider still reads before it throws, or nothing while it works.
        /// </summary>
        public string? OnlyReadable { get; set; }

        /// <summary>A node the provider puts into the handles of its own id, or nothing.</summary>
        public NodeState? HandleNode { get; set; }

        /// <summary>The status of the values that are not good, by path.</summary>
        public ConcurrentDictionary<string, StatusCode> Statuses { get; } = new();

        /// <summary>The namespace index of the provider.</summary>
        public ushort NamespaceIndex { get; private set; }

        /// <summary>Whether <see cref="StopAsync"/> ran.</summary>
        public bool Stopped { get; private set; }

        /// <summary>The number of reads the provider still answered when <see cref="StopAsync"/> ran.</summary>
        public int ReadsAtStop { get; private set; }

        /// <summary>The value of the node Speed when the provider starts.</summary>
        public double InitialSpeed { get; init; } = 42.0;

        /// <summary>The value of the node Level when the provider starts.</summary>
        public double InitialLevel { get; init; } = 100.0;

        /// <summary>The upper end of the EURange of the node Level.</summary>
        public double LevelHigh { get; init; } = 200;

        /// <summary>The EURange of the node Level when another node manager owns it.</summary>
        public NodeId ForeignRange { get; init; }

        /// <summary>The name of a numeric DataType that only this provider has.</summary>
        public string? OwnDataType { get; init; }

        /// <summary>The supertype of the ReferenceType Flows.</summary>
        public NodeId FlowsSuperType { get; init; } = ReferenceTypeIds.NonHierarchicalReferences;

        /// <summary>The supertype of <see cref="OwnDataType"/>.</summary>
        public NodeId OwnSuperType { get; init; } = DataTypeIds.Double;

        /// <summary>Whether the node Level has the own EURange besides the one of another node manager.</summary>
        public bool HasBothRanges { get; init; }

        /// <summary>The path of an additional object, or nothing.</summary>
        public string? Extra { get; init; }

        /// <summary>The path of an additional variable with the value 5, or nothing.</summary>
        public string? ExtraVariable { get; init; }

        /// <summary>The path of a node whose references cannot be read, or nothing.</summary>
        public string? Unreachable { get; set; }

        /// <summary>Runs before every read of the provider.</summary>
        public Func<ValueTask>? BeforeRead { get; set; }

        /// <summary>Runs before every read of a node, by path.</summary>
        public ConcurrentDictionary<string, Func<ValueTask>> BeforeReadOf { get; } = new();

        /// <summary>Runs with the path of a node right when its Value is to be read.</summary>
        public Action<string>? ValueRead { get; set; }

        /// <summary>Runs before the provider answers for the metadata of a node.</summary>
        public Func<ValueTask>? BeforeMetadata { get; set; }

        /// <summary>Cancels the last read the host asked for.</summary>
        public CancellationToken LastReadToken { get; private set; }

        /// <summary>
        /// Whether the host read the MinimumSamplingInterval of a variable for a user.
        /// </summary>
        public bool IsIntervalReadForUser { get; private set; }

        /// <summary>Runs before every change of a reference another provider makes.</summary>
        public Func<ValueTask>? BeforeReferenceChange { get; set; }

        /// <summary>Runs after every change of a reference another provider makes.</summary>
        public Action? AfterReferenceChange { get; set; }

        /// <summary>The MinimumSamplingInterval of the variables that have one, by path.</summary>
        public ConcurrentDictionary<string, double> MinimumSamplingIntervals { get; } = new();

        /// <summary>The path of a node the provider does not have, or nothing.</summary>
        public string? Omitted { get; init; }

        /// <summary>Changes to the metadata of a node, by path.</summary>
        public ConcurrentDictionary<string, Action<NodeMetadata>> Overlays { get; } = new();

        /// <summary>
        /// Changes to the metadata of a node for the user of a request, by path.
        /// </summary>
        public ConcurrentDictionary<string, Action<NodeMetadata>> UserOverlays { get; } = new();

        /// <summary>Removes the changes to the metadata.</summary>
        public void ClearOverlays()
        {
            Overlays.Clear();
            UserOverlays.Clear();
        }

        /// <summary>The nodes for which the host passed on references of other node managers.</summary>
        public ConcurrentQueue<NodeId> ReferenceSources { get; } = new();

        /// <summary>The operations the host passed on, as "service path".</summary>
        public ConcurrentQueue<string> Received { get; } = new();

        /// <summary>The number of times the host asked for the metadata of a node.</summary>
        public int MetadataReads => Volatile.Read(ref m_metadataReads);

        /// <summary>Removes the references of a type that <see cref="Refer"/> added to a node.</summary>
        public void ForgetReferences(string source, NodeId referenceTypeId)
        {
            ForgetReferences(source, typeId => typeId == referenceTypeId);
        }

        /// <summary>Removes the references of some types that <see cref="Refer"/> added to a node.</summary>
        public void ForgetReferences(string source, Predicate<NodeId> referenceTypes)
        {
            List<ProviderReference> references = m_nodes[source].References;
            lock (m_referencesLock)
            {
                references.RemoveAll(reference => referenceTypes(reference.ReferenceTypeId));
            }
        }

        /// <summary>Empties <see cref="Received"/>.</summary>
        public void ForgetReceived()
        {
            while (Received.TryDequeue(out _))
            {
            }
        }

        public NodeId Id(string path)
        {
            return new NodeId(path, NamespaceIndex);
        }

        public ValueTask StartAsync(
            INodeProviderContext context,
            ExternalReferences references,
            CancellationToken cancellationToken)
        {
            Context = context;
            NamespaceIndex = (ushort)context.NamespaceUris.GetIndexOrAppend(m_namespaceUri);

            Add("Plant", NodeClass.Object, ObjectTypeIds.FolderType, default);
            Add("Plant.Line", NodeClass.Object, ObjectTypeIds.FolderType, default);
            Add("Plant.Line.Station", NodeClass.Object, ObjectTypeIds.BaseObjectType, default);
            Add("Plant.Line.Station.Speed", NodeClass.Variable, VariableTypeIds.BaseDataVariableType, Variant.From(InitialSpeed));
            Link("Plant", ReferenceTypeIds.Organizes, "Plant.Line");
            Link("Plant.Line", ReferenceTypeIds.Organizes, "Plant.Line.Station");
            Link("Plant.Line.Station", ReferenceTypeIds.HasComponent, "Plant.Line.Station.Speed");

            Add("Plant.Line.Secret", NodeClass.Object, ObjectTypeIds.BaseObjectType, default);
            Link("Plant.Line", ReferenceTypeIds.Organizes, "Plant.Line.Secret");
            Add("Tools", NodeClass.Object, ObjectTypeIds.BaseObjectType, default);
            Add("Tools.Echo", NodeClass.Method, NodeId.Null, default);
            Link("Tools", ReferenceTypeIds.HasComponent, "Tools.Echo");
            Add("Tools.Level", NodeClass.Variable, VariableTypeIds.AnalogUnitRangeType, Variant.From(InitialLevel));
            Link("Tools", ReferenceTypeIds.HasComponent, "Tools.Level");
            Add(
                "Tools.Level.EURange",
                NodeClass.Variable,
                VariableTypeIds.PropertyType,
                Variant.FromStructure(new Range { Low = 0, High = LevelHigh }));
            if (ForeignRange.IsNull || HasBothRanges)
            {
                Link("Tools.Level", ReferenceTypeIds.HasProperty, "Tools.Level.EURange");
            }
            if (!ForeignRange.IsNull)
            {
                m_nodes["Tools.Level"].References.Add(
                    new ProviderReference(ReferenceTypeIds.HasProperty, false, ForeignRange));
            }
            Add("ToolsType", NodeClass.ObjectType, NodeId.Null, default);
            Add("ToolsType.Echo", NodeClass.Method, NodeId.Null, default);
            Link("ToolsType", ReferenceTypeIds.HasComponent, "ToolsType.Echo");

            // types of the provider, which the type tree of the server does not know.
            Add("SpecialToolsType", NodeClass.ObjectType, NodeId.Null, default);
            Link("ToolsType", ReferenceTypeIds.HasSubtype, "SpecialToolsType");
            Derive("ToolsType", ObjectTypeIds.FileType);
            Add("Flows", NodeClass.ReferenceType, NodeId.Null, default);
            Add("Feeds", NodeClass.ReferenceType, NodeId.Null, default);
            Link("Flows", ReferenceTypeIds.HasSubtype, "Feeds");
            Derive("Flows", FlowsSuperType);
            Add("Circular", NodeClass.ReferenceType, NodeId.Null, default);
            Link("Circular", ReferenceTypeIds.HasSubtype, "Circular");
            Add("Measurement", NodeClass.DataType, NodeId.Null, default);
            Add("Temperature", NodeClass.DataType, NodeId.Null, default);
            Link("Measurement", ReferenceTypeIds.HasSubtype, "Temperature");
            Derive("Measurement", DataTypeIds.Double);
            Add("Label", NodeClass.DataType, NodeId.Null, default);
            Derive("Label", DataTypeIds.String);
            if (OwnDataType != null)
            {
                Add(OwnDataType, NodeClass.DataType, NodeId.Null, default);
                Derive(OwnDataType, OwnSuperType);
            }

            // the root hangs below the Objects folder of the server node manager.
            m_nodes["Plant"].References.Add(
                new ProviderReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder));
            references.Add(ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, Id("Plant"));
            if (Extra != null)
            {
                Add(Extra, NodeClass.Object, ObjectTypeIds.BaseObjectType, default);
            }
            if (ExtraVariable != null)
            {
                Add(ExtraVariable, NodeClass.Variable, VariableTypeIds.BaseDataVariableType, Variant.From(5.0));
            }
            if (Omitted != null)
            {
                m_nodes.Remove(Omitted, out _);
            }
            return default;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            ReadsAtStop = Volatile.Read(ref m_activeReads);
            Stopped = true;
            return default;
        }

        public ValueTask<NodeHandle?> ResolveAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            if (nodeId.NamespaceIndex != NamespaceIndex || !nodeId.TryGetValue(out string path))
            {
                return new ValueTask<NodeHandle?>((NodeHandle?)null);
            }
            bool exists = m_nodes.ContainsKey(path);
            // the form of the id says that it is a node of this provider, not that it exists.
            return new ValueTask<NodeHandle?>(exists || path.StartsWith("Remote.", StringComparison.Ordinal)
                ? new NodeHandle
                {
                    NodeId = nodeId,
                    Validated = exists,
                    Node = HandleNode?.NodeId == nodeId ? HandleNode! : null!
                }
                : null);
        }

        /// <summary>Changes the value of a node.</summary>
        public void SetValue(string path, Variant value)
        {
            m_nodes[path].Value = value;
        }

        /// <summary>Adds a reference to a node of the provider.</summary>
        public void Refer(string source, NodeId referenceTypeId, ExpandedNodeId targetId)
        {
            List<ProviderReference> references = m_nodes[source].References;
            lock (m_referencesLock)
            {
                references.Add(new ProviderReference(referenceTypeId, false, targetId));
            }
        }

        public async ValueTask<NodeMetadata?> GetMetadataAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref m_metadataReads);
            if (BeforeMetadata is { } beforeMetadata)
            {
                await beforeMetadata().ConfigureAwait(false);
            }
            if (!TryGet(handle, out Node? node))
            {
                return null;
            }
            var metadata = new NodeMetadata(handle, handle.NodeId)
            {
                NodeClass = node.NodeClass,
                BrowseName = new QualifiedName(node.Name, node.Name == BrowseNames.EURange ? (ushort)0 : NamespaceIndex),
                DisplayName = new LocalizedText(node.Name),
                TypeDefinition = node.TypeDefinition
            };
            if (node.Name == "Secret")
            {
                metadata.RolePermissions = SecretPermissions;
            }
            if (node.NodeClass == NodeClass.Method)
            {
                metadata.Executable = true;
            }
            if (node.NodeClass == NodeClass.Variable)
            {
                metadata.DataType = DataTypeIds.Double;
                metadata.ValueRank = ValueRanks.Scalar;
                metadata.AccessLevel = AccessLevels.CurrentReadOrWrite;
            }
            if (handle.NodeId.TryGetValue(out string path) &&
                Overlays.TryGetValue(path, out Action<NodeMetadata>? overlay))
            {
                overlay(metadata);
            }
            if (context != null && path != null &&
                UserOverlays.TryGetValue(path, out Action<NodeMetadata>? userOverlay))
            {
                userOverlay(metadata);
            }
            return metadata;
        }

        public ValueTask<ArrayOf<ProviderReference>> GetReferencesAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            if (!TryGet(handle, out Node? node))
            {
                return new ValueTask<ArrayOf<ProviderReference>>([]);
            }
            if (Unreachable != null && handle.NodeId == Id(Unreachable))
            {
                throw new ServiceResultException(StatusCodes.BadDeviceFailure);
            }
            lock (m_referencesLock)
            {
                var references = new List<ProviderReference>(node.References.Count + 1)
                {
                    new(ReferenceTypeIds.HasTypeDefinition, false, node.TypeDefinition)
                };
                references.AddRange(node.References);
                return new ValueTask<ArrayOf<ProviderReference>>(references);
            }
        }

        public async ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref m_activeReads);
            LastReadToken = cancellationToken;
            IsIntervalReadForUser |= !context.IsServerInitiated &&
                operations.Span[0].Request.AttributeId == Attributes.MinimumSamplingInterval;
            try
            {
                for (int ii = 0; ValueRead is { } valueRead && ii < operations.Length; ii++)
                {
                    if (operations.Span[ii].Request.AttributeId == Attributes.Value)
                    {
                        valueRead(operations.Span[ii].Handle!.NodeId.IdentifierAsString);
                    }
                }
                if (BeforeRead is { } beforeRead)
                {
                    await beforeRead().ConfigureAwait(false);
                }
                for (int ii = 0; !BeforeReadOf.IsEmpty && ii < operations.Length; ii++)
                {
                    if (BeforeReadOf.TryGetValue(
                        operations.Span[ii].Handle!.NodeId.IdentifierAsString, out Func<ValueTask>? beforeReadOf))
                    {
                        await beforeReadOf().ConfigureAwait(false);
                    }
                }
                Read(operations.Span);
            }
            finally
            {
                Interlocked.Decrement(ref m_activeReads);
            }
        }

        private void Read(ReadOnlySpan<ReadOperation> operations)
        {
            string? onlyReadable = OnlyReadable;
            foreach (ReadOperation operation in operations)
            {
                string path = operation.Handle!.NodeId.IdentifierAsString;
                if (onlyReadable != null && path != onlyReadable)
                {
                    continue;
                }
                Received.Enqueue(operation.Request.AttributeId switch
                {
                    Attributes.MinimumSamplingInterval => "Read the interval of ",
                    Attributes.DisplayName => "Read the name of ",
                    _ => "Read "
                } + path);
                if (!TryGet(operation.Handle, out Node? node))
                {
                    operation.SetError(StatusCodes.BadNodeIdUnknown);
                }
                else if (operation.Request.AttributeId == Attributes.Value && node.NodeClass == NodeClass.Variable)
                {
                    ReadResults.TryGetValue(path, out ServiceResult? result);
                    operation.SetResult(
                        Statuses.TryGetValue(path, out StatusCode status)
                            ? new DataValue(node.Value, status)
                            : new DataValue(node.Value),
                        result);
                }
                else if (operation.Request.AttributeId == Attributes.MinimumSamplingInterval &&
                    MinimumSamplingIntervals.TryGetValue(path, out double interval))
                {
                    operation.SetResult(new DataValue(Variant.From(interval)));
                }
                else if (AttributeStatuses.TryGetValue(operation.Request.AttributeId, out StatusCode refused))
                {
                    operation.SetResult(new DataValue(Variant.Null, refused));
                }
                else if (OwnAttributes.TryGetValue(operation.Request.AttributeId, out Variant value))
                {
                    operation.SetResult(new DataValue(value));
                }
                // the host answers the other attributes with the metadata.
            }
            if (onlyReadable != null)
            {
                throw new InvalidOperationException("The device is gone.");
            }
        }

        public ValueTask WriteAsync(
            OperationContext context,
            ReadOnlyMemory<WriteOperation> operations,
            CancellationToken cancellationToken)
        {
            foreach (WriteOperation operation in operations.Span)
            {
                Received.Enqueue("Write " + operation.Handle!.NodeId.IdentifierAsString);
                if (!TryGet(operation.Handle, out Node? node) ||
                    node.NodeClass != NodeClass.Variable ||
                    operation.Request.AttributeId != Attributes.Value)
                {
                    operation.SetError(StatusCodes.BadNotWritable);
                    continue;
                }
                node.Value = operation.Request.Value.WrappedValue;
                operation.SetError(ServiceResult.Good);
            }
            return default;
        }

        public ValueTask CallAsync(
            OperationContext context,
            ReadOnlyMemory<CallOperation> operations,
            CancellationToken cancellationToken)
        {
            foreach (CallOperation operation in operations.Span)
            {
                Received.Enqueue("Call " + operation.Method!.NodeId.IdentifierAsString);
                if (operation.Method.NodeId != Id("Tools.Echo"))
                {
                    operation.SetError(StatusCodes.BadMethodInvalid);
                    continue;
                }
                operation.SetResult(new CallMethodResult
                {
                    StatusCode = StatusCodes.Good,
                    OutputArguments = operation.Request.InputArguments
                });
            }
            return default;
        }

        public async ValueTask AddReferencesAsync(ExternalReferences references, CancellationToken cancellationToken)
        {
            if (BeforeReferenceChange is { } beforeChange)
            {
                await beforeChange().ConfigureAwait(false);
            }
            foreach (ExternalReference reference in references.Declared)
            {
                ReferenceSources.Enqueue(reference.SourceId);
                if (reference.SourceId.NamespaceIndex == NamespaceIndex &&
                    reference.SourceId.TryGetValue(out string path) &&
                    m_nodes.TryGetValue(path, out Node? node))
                {
                    lock (m_referencesLock)
                    {
                        var added = new ProviderReference(reference.ReferenceTypeId, reference.IsInverse, reference.TargetId);
                        if (!node.References.Contains(added))
                        {
                            node.References.Add(added);
                        }
                    }
                }
            }
            AfterReferenceChange?.Invoke();
        }

        public async ValueTask<bool> RemoveReferenceAsync(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId,
            CancellationToken cancellationToken)
        {
            if (BeforeReferenceChange is { } beforeChange)
            {
                await beforeChange().ConfigureAwait(false);
            }
            if (!sourceId.TryGetValue(out string path) || !m_nodes.TryGetValue(path, out Node? node))
            {
                return false;
            }
            bool removed;
            lock (m_referencesLock)
            {
                removed = node.References.Remove(new ProviderReference(referenceTypeId, isInverse, targetId));
            }
            AfterReferenceChange?.Invoke();
            return removed;
        }

        private void Add(string path, NodeClass nodeClass, NodeId typeDefinition, Variant value)
        {
            int dot = path.LastIndexOf('.', StringComparison.Ordinal);
            m_nodes[path] = new Node(dot < 0 ? path : path[(dot + 1)..], nodeClass, typeDefinition) { Value = value };
        }

        private void Link(string source, NodeId referenceTypeId, string target)
        {
            m_nodes[source].References.Add(new ProviderReference(referenceTypeId, false, Id(target)));
            m_nodes[target].References.Add(new ProviderReference(referenceTypeId, true, Id(source)));
        }

        private void Derive(string type, NodeId superTypeId)
        {
            m_nodes[type].References.Add(new ProviderReference(ReferenceTypeIds.HasSubtype, true, superTypeId));
        }

        private bool TryGet(NodeHandle? handle, out Node node)
        {
            if (handle != null && handle.NodeId.TryGetValue(out string path) &&
                m_nodes.TryGetValue(path, out Node? found))
            {
                node = found;
                return true;
            }
            node = null!;
            return false;
        }

        private sealed class Node(string name, NodeClass nodeClass, NodeId typeDefinition)
        {
            public string Name { get; } = name;
            public NodeClass NodeClass { get; } = nodeClass;
            public NodeId TypeDefinition { get; } = typeDefinition;
            public Variant Value { get; set; }
            public List<ProviderReference> References { get; } = [];
        }

        private readonly string m_namespaceUri;
        private readonly ConcurrentDictionary<string, Node> m_nodes = new();
        private readonly Lock m_referencesLock = new();
        private int m_metadataReads;
        private int m_activeReads;
    }

    /// <summary>
    /// Replaces a node of the raw provider while it is published, by default with a variable.
    /// </summary>
    internal sealed class ReplacingNodeManager(
        INodeProviderContext context,
        ApplicationConfiguration configuration,
        NodeId replaced,
        Func<NodeId, NodeState>? replacement,
        string namespaceUri,
        Func<NodeHandle, NodeMetadata?>? permissions = null)
        : AsyncCustomNodeManager(context, configuration, namespaceUri), INodeManagerNodeOverrides, IAsyncNodeManager
    {
        public ArrayOf<NodeId> OverriddenNodeIds { get; } = [replaced];

        ValueTask<NodeMetadata?> IAsyncNodeManager.GetPermissionMetadataAsync(
            OperationContext context,
            NodeHandle targetHandle,
            BrowseResultMask resultMask,
            Dictionary<NodeId, Variant[]> uniqueNodesServiceAttributesCache,
            bool permissionsOnly,
            CancellationToken cancellationToken)
        {
            return permissions == null
                ? GetPermissionMetadataAsync(
                    context,
                    targetHandle,
                    resultMask,
                    uniqueNodesServiceAttributesCache,
                    permissionsOnly,
                    cancellationToken)
                : new ValueTask<NodeMetadata?>(permissions(targetHandle));
        }

        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            definition.AddNodes(_ =>
            [
                replacement?.Invoke(OverriddenNodeIds[0]) ?? new BaseDataVariableState(null)
                {
                    NodeId = OverriddenNodeIds[0],
                    BrowseName = new QualifiedName("Replaced", OverriddenNodeIds[0].NamespaceIndex),
                    DisplayName = LocalizedText.From("Replaced"),
                    TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                    DataType = DataTypeIds.Double,
                    ValueRank = ValueRanks.Scalar,
                    Value = Variant.From(1.0)
                }
            ]);
        }
    }

    /// <summary>
    /// A raw provider with the required members only, which the host disposes.
    /// </summary>
    public sealed class ReadOnlyNodeProvider(DictionaryNodeProvider inner) : INodeProvider, IDisposable
    {
        /// <summary>Completes when the host disposes the provider.</summary>
        public Task Disposed => m_disposed.Task;

        /// <summary>Whether the host has disposed the provider.</summary>
        public bool IsDisposed => m_disposed.Task.IsCompleted;

        /// <summary>Whether the provider had stopped when the host disposed it.</summary>
        public bool IsStoppedAtDispose { get; private set; }

        /// <summary>How often the host disposed the provider.</summary>
        public int Disposals => Volatile.Read(ref m_disposals);

        /// <inheritdoc/>
        public void Dispose()
        {
            Interlocked.Increment(ref m_disposals);
            IsStoppedAtDispose = inner.Stopped;
            m_disposed.TrySetResult(true);
        }

        /// <summary>The provider with the nodes.</summary>
        public DictionaryNodeProvider Inner => inner;

        public ArrayOf<string> NamespaceUris => inner.NamespaceUris;

        public NodeId Id(string path)
        {
            return inner.Id(path);
        }

        public ValueTask StartAsync(
            INodeProviderContext context, ExternalReferences references, CancellationToken cancellationToken)
        {
            return inner.StartAsync(context, references, cancellationToken);
        }

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            return inner.StopAsync(cancellationToken);
        }

        public ValueTask<NodeHandle?> ResolveAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            return inner.ResolveAsync(nodeId, cancellationToken);
        }

        public ValueTask<NodeMetadata?> GetMetadataAsync(
            OperationContext? context, NodeHandle handle, CancellationToken cancellationToken)
        {
            return inner.GetMetadataAsync(context, handle, cancellationToken);
        }

        public ValueTask<ArrayOf<ProviderReference>> GetReferencesAsync(
            OperationContext? context, NodeHandle handle, CancellationToken cancellationToken)
        {
            return inner.GetReferencesAsync(context, handle, cancellationToken);
        }

        public ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken)
        {
            return inner.ReadAsync(context, maxAge, operations, cancellationToken);
        }

        private readonly TaskCompletionSource<bool> m_disposed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int m_disposals;
    }
}
