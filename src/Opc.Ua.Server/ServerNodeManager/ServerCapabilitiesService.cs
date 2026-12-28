// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The server capabilities in namespace 0, hosted by the <see cref="ServerNodeManager"/> that
    /// owns their nodes: the aggregate functions and modelling rules of
    /// <c>Server/ServerCapabilities</c>, the published conformance units and server profiles, the
    /// <c>HistoryServerCapabilities</c> rolled up from the registered historians and the Server
    /// object EventNotifier. The service owns no nodes; it adds them through the server node
    /// manager (<see cref="IServerNodeManagerHost"/>).
    /// </summary>
    public sealed class ServerCapabilitiesService : IServerCapabilitiesRegistry
    {
        /// <summary>
        /// Creates the capabilities of the server whose namespace 0 is owned by
        /// <paramref name="host"/>.
        /// </summary>
        internal ServerCapabilitiesService(IServerNodeManagerHost host, ILogger logger)
        {
            m_host = host;
            m_logger = logger;
        }

        /// <summary>
        /// Drops the cached history capabilities when the host tears down. Called under the
        /// host's address-space access.
        /// </summary>
        internal void ClearHistoryCapabilities()
        {
            m_historyCapabilities = null;
        }

        /// <inheritdoc/>
        public async ValueTask<HistoryServerCapabilitiesState> GetDefaultHistoryCapabilitiesAsync(CancellationToken cancellationToken = default)
        {
            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                // search the Node in PredefinedNodes.
                HistoryServerCapabilitiesState historyServerCapabilitiesNode
                    = m_historyCapabilities ??
                        m_host.FindPredefinedNode<HistoryServerCapabilitiesState>(
                            ObjectIds.HistoryServerCapabilities);

                if (historyServerCapabilitiesNode == null)
                {
                    // create new node if not found.
                    historyServerCapabilitiesNode = new HistoryServerCapabilitiesState(null);

                    _ = await m_host.CreateNodeAsync(
                        m_host.SystemContext,
                        default,
                        ReferenceTypeIds.HasComponent,
                        QualifiedName.From(BrowseNames.HistoryServerCapabilities),
                        historyServerCapabilitiesNode,
                        cancellationToken).ConfigureAwait(false);

                    historyServerCapabilitiesNode.MaxReturnDataValues!.Value = 0;
                    historyServerCapabilitiesNode.MaxReturnEventValues!.Value = 0;

                    ServerCapabilitiesState parent = m_host.FindPredefinedNode<ServerCapabilitiesState>(
                        ObjectIds.Server_ServerCapabilities);

                    if (parent != null)
                    {
                        parent.AddReference(
                            ReferenceTypeIds.HasComponent,
                            false,
                            historyServerCapabilitiesNode.NodeId);
                        historyServerCapabilitiesNode.AddReference(
                            ReferenceTypeIds.HasComponent,
                            true,
                            parent.NodeId);
                    }

                    await m_host.AddPredefinedNodeAsync(historyServerCapabilitiesNode, cancellationToken).ConfigureAwait(false);
                }

                // Overlay the registered-historian rollup onto the
                // capabilities node so the values reflect what the
                // installed providers actually advertise. Runs whether
                // the node was found in the predefined nodeset or
                // freshly created above.
                Historian.HistorianNodeCapabilities? rolled = await RollUpHistorianCapabilitiesAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (rolled != null)
                {
                    historyServerCapabilitiesNode.AccessHistoryDataCapability!.Value =
                        rolled.ReadRawData ||
                        rolled.ReadModifiedData ||
                        rolled.ReadAtTime ||
                        rolled.ReadProcessedData ||
                        rolled.ReadStructuredData ||
                        rolled.ReadModifiedStructuredData ||
                        rolled.ReadAtTimeStructuredData;
                    historyServerCapabilitiesNode.AccessHistoryEventsCapability!.Value =
                        rolled.ReadEventHistory;
                    historyServerCapabilitiesNode.MaxReturnDataValues!.Value =
                        rolled.MaxReturnDataValues;
                    historyServerCapabilitiesNode.MaxReturnEventValues!.Value =
                        rolled.MaxReturnEventValues;
                    historyServerCapabilitiesNode.ReplaceDataCapability!.Value = rolled.ReplaceData;
                    historyServerCapabilitiesNode.UpdateDataCapability!.Value = rolled.UpdateData;
                    historyServerCapabilitiesNode.InsertAnnotationCapability!.Value = rolled.InsertAnnotation;
                    historyServerCapabilitiesNode.InsertDataCapability!.Value = rolled.InsertData;
                    historyServerCapabilitiesNode.DeleteRawCapability!.Value = rolled.DeleteRaw;
                    historyServerCapabilitiesNode.DeleteAtTimeCapability!.Value = rolled.DeleteAtTime;
                    historyServerCapabilitiesNode.InsertEventCapability!.Value = rolled.InsertEvent;
                    historyServerCapabilitiesNode.ReplaceEventCapability!.Value = rolled.ReplaceEvent;
                    historyServerCapabilitiesNode.UpdateEventCapability!.Value = rolled.UpdateEvent;
                    historyServerCapabilitiesNode.DeleteEventCapability!.Value = rolled.DeleteEvent;
                    historyServerCapabilitiesNode.ServerTimestampSupported!.Value = rolled.ServerTimestampSupported;
                }

                m_historyCapabilities = historyServerCapabilitiesNode;
                return m_historyCapabilities;
            }
            finally
            {
                m_host.ExitAddressSpace();
            }
        }

        /// <inheritdoc/>
        public async ValueTask UpdateServerEventNotifierAsync(CancellationToken cancellationToken = default)
        {
            // Refresh the server-wide capability object first.
            _ = await GetDefaultHistoryCapabilitiesAsync(cancellationToken)
                .ConfigureAwait(false);
            Historian.HistorianNodeCapabilities? serverHistory = null;
            if (m_host.Server is Historian.IHistorianRegistryProvider registry)
            {
                Historian.IHistorianProvider? provider =
                    registry.HistorianRegistry.Resolve(ObjectIds.Server);
                if (provider != null &&
                    await provider.IsHistorizingAsync(
                        ObjectIds.Server,
                        cancellationToken).ConfigureAwait(false))
                {
                    serverHistory = await provider.GetCapabilitiesAsync(
                        ObjectIds.Server,
                        cancellationToken).ConfigureAwait(false);
                }
            }

            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                // Find the Server object
                ServerObjectState serverObject = m_host.FindPredefinedNode<ServerObjectState>(
                    ObjectIds.Server);

                if (serverObject != null)
                {
                    // Update EventNotifier based on history capabilities
                    byte eventNotifier = serverObject.EventNotifier;

                    // EventNotifier history bits describe historical events,
                    // not historical variable data.
                    if (serverHistory?.ReadEventHistory == true)
                    {
                        eventNotifier |= EventNotifiers.HistoryRead;
                    }
                    else
                    {
                        eventNotifier = (byte)(eventNotifier & ~EventNotifiers.HistoryRead);
                    }

                    // Set HistoryWrite bit if history update capabilities are enabled
                    if (serverHistory?.SupportsAnyEventUpdate == true)
                    {
                        eventNotifier |= EventNotifiers.HistoryWrite;
                    }
                    else
                    {
                        eventNotifier = (byte)(eventNotifier & ~EventNotifiers.HistoryWrite);
                    }

                    serverObject.EventNotifier = eventNotifier;
                }
            }
            finally
            {
                m_host.ExitAddressSpace();
            }
        }

        /// <inheritdoc/>
        public async ValueTask AddAggregateFunctionAsync(
            NodeId aggregateId,
            string aggregateName,
            bool isHistorical,
            CancellationToken cancellationToken = default)
        {
            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                var state = new FolderState(null)
                {
                    SymbolicName = aggregateName,
                    ReferenceTypeId = ReferenceTypeIds.HasComponent,
                    TypeDefinitionId = ObjectTypeIds.AggregateFunctionType,
                    NodeId = aggregateId,
                    BrowseName = new QualifiedName(aggregateName, aggregateId.NamespaceIndex)
                };
                state.DisplayName = LocalizedText.From(state.BrowseName.Name!);
                state.WriteMask = AttributeWriteMask.None;
                state.UserWriteMask = AttributeWriteMask.None;
                state.EventNotifier = EventNotifiers.None;

                NodeState folder = m_host.FindPredefinedNode<BaseObjectState>(
                    ObjectIds.Server_ServerCapabilities_AggregateFunctions);

                if (folder != null)
                {
                    folder.AddReference(ReferenceTypeIds.Organizes, false, state.NodeId);
                    state.AddReference(ReferenceTypeIds.Organizes, true, folder.NodeId);
                }

                if (isHistorical)
                {
                    folder = m_host.FindPredefinedNode<BaseObjectState>(
                        ObjectIds.HistoryServerCapabilities_AggregateFunctions);

                    if (folder != null)
                    {
                        folder.AddReference(ReferenceTypeIds.Organizes, false, state.NodeId);
                        state.AddReference(ReferenceTypeIds.Organizes, true, folder.NodeId);
                    }
                }

                await m_host.AddPredefinedNodeAsync(state, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                m_host.ExitAddressSpace();
            }
        }

        /// <inheritdoc/>
        public async ValueTask AddModellingRuleAsync(
            NodeId modellingRuleId,
            string modellingRuleName,
            CancellationToken cancellationToken = default)
        {
            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                var state = new FolderState(null)
                {
                    SymbolicName = modellingRuleName,
                    ReferenceTypeId = ReferenceTypeIds.HasComponent,
                    TypeDefinitionId = ObjectTypeIds.ModellingRuleType,
                    NodeId = modellingRuleId,
                    BrowseName = new QualifiedName(modellingRuleName, modellingRuleId.NamespaceIndex)
                };
                state.DisplayName = LocalizedText.From(state.BrowseName.Name!);
                state.WriteMask = AttributeWriteMask.None;
                state.UserWriteMask = AttributeWriteMask.None;
                state.EventNotifier = EventNotifiers.None;

                NodeState folder = m_host.FindPredefinedNode<BaseObjectState>(
                    ObjectIds.Server_ServerCapabilities_ModellingRules);

                if (folder != null)
                {
                    folder.AddReference(ReferenceTypeIds.Organizes, false, state.NodeId);
                    state.AddReference(ReferenceTypeIds.Organizes, true, folder.NodeId);
                }

                await m_host.AddPredefinedNodeAsync(state, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                m_host.ExitAddressSpace();
            }
        }

        /// <inheritdoc/>
        public ValueTask PublishConformanceUnitsAsync(
            ArrayOf<QualifiedName> conformanceUnits,
            ArrayOf<string> serverProfiles,
            CancellationToken cancellationToken = default)
        {
            return PublishConformanceUnitsAsync(conformanceUnits, serverProfiles,
                ReadConformanceImage(null), cancellationToken);
        }

        /// <summary>
        /// Refreshes the diagnostics values for the routing image observed by the catalog publisher.
        /// </summary>
        internal async ValueTask PublishConformanceUnitsAsync(
            ArrayOf<QualifiedName> conformanceUnits,
            ArrayOf<string> serverProfiles,
            ConformanceUnitsManager.ConformanceReadImage? image,
            CancellationToken cancellationToken)
        {
            using ServerNodeManager.HostOperation nodeOperation = await m_host.EnterAddressSpaceAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(image, ReadConformanceImage(null)))
                {
                    return;
                }
                BaseVariableState? conformanceUnitsNode = m_host.FindPredefinedNode<BaseVariableState>(
                    VariableIds.Server_ServerCapabilities_ConformanceUnits);

                if (conformanceUnitsNode != null)
                {
                    conformanceUnitsNode.ValueSource = ServerDiagnosticsService.ReadThrough(ReadConformanceValue);
                }

                BaseVariableState? profileArrayNode = m_host.FindPredefinedNode<BaseVariableState>(
                    VariableIds.Server_ServerCapabilities_ServerProfileArray);

                // The profiles the server declares itself (from configuration)
                // are taken from the first publish on and always kept. The
                // contributed ones are replaced on every publish, so a profile
                // no contributor reports any more disappears.
                if (profileArrayNode is not null && m_declaredServerProfiles is null)
                {
                    var declared = new List<string>();
                    if (profileArrayNode.Value.TryGetValue(out ArrayOf<string> existing))
                    {
                        foreach (string profile in existing)
                        {
                            if (!string.IsNullOrEmpty(profile) && !declared.Contains(profile))
                            {
                                declared.Add(profile);
                            }
                        }
                    }
                    m_declaredServerProfiles = declared;
                }

                var catalog = new ConformanceUnitsManager.ConformanceReadImage(m_host.NodeManager, conformanceUnits, serverProfiles);
                if (image is null)
                {
                    Volatile.Write(ref m_initialConformanceRefresh, catalog);
                }
                else
                {
                    ConformanceRefresh refresh = m_conformanceRefreshes.GetValue(
                        image, static key => new ConformanceRefresh(key));
                    Volatile.Write(ref refresh.Catalog, catalog);
                }
                if (conformanceUnitsNode is not null)
                {
                    conformanceUnitsNode.Value = Variant.From(conformanceUnits);
                    conformanceUnitsNode.ClearChangeMasks(m_host.SystemContext, false);
                }
                if (profileArrayNode is not null)
                {
                    profileArrayNode.ValueSource = ServerDiagnosticsService.ReadThrough(ReadConformanceValue);
                    profileArrayNode.Value = Variant.From(MergeDeclaredProfiles(serverProfiles));
                    profileArrayNode.ClearChangeMasks(m_host.SystemContext, false);
                }
            }
            finally
            {
                m_host.ExitAddressSpace();
            }
        }

        private ConformanceUnitsManager.ConformanceReadImage? ReadConformanceImage(OperationContext? context)
        {
            return (m_host.Server.TryGetNodeManager() as INodeManagerReadImageSource)
                ?.GetReadImage(context, m_host.NodeManager) as ConformanceUnitsManager.ConformanceReadImage;
        }

        private ServiceResult ReadConformanceValue(ISystemContext context, NodeState node, ref Variant value)
        {
            ConformanceUnitsManager.ConformanceReadImage? image = ReadConformanceImage(
                (context as ServerSystemContext)?.OperationContext);
            if (image is null)
            {
                image = Volatile.Read(ref m_initialConformanceRefresh);
            }
            else if (m_conformanceRefreshes.TryGetValue(image, out ConformanceRefresh? refresh))
            {
                image = Volatile.Read(ref refresh.Catalog);
            }
            if (image is not null)
            {
                value = node.NodeId == VariableIds.Server_ServerCapabilities_ConformanceUnits
                    ? Variant.From(image.Units)
                    : Variant.From(MergeDeclaredProfiles(image.Profiles));
            }
            return ServiceResult.Good;
        }

        private ArrayOf<string> MergeDeclaredProfiles(ArrayOf<string> serverProfiles)
        {
            var merged = new List<string>(m_declaredServerProfiles ?? []);
            foreach (string profile in serverProfiles)
            {
                if (!string.IsNullOrEmpty(profile) && !merged.Contains(profile))
                {
                    merged.Add(profile);
                }
            }
            return merged.ToArrayOf();
        }

        private sealed class ConformanceRefresh(ConformanceUnitsManager.ConformanceReadImage catalog)
        {
            internal ConformanceUnitsManager.ConformanceReadImage Catalog = catalog;
        }

        private readonly ConditionalWeakTable<ConformanceUnitsManager.ConformanceReadImage, ConformanceRefresh>
            m_conformanceRefreshes = new();
        private ConformanceUnitsManager.ConformanceReadImage? m_initialConformanceRefresh;

        /// <summary>
        /// Aggregates the per-node capabilities advertised by every
        /// historian provider of the server, those of the node managers
        /// included, into a single union view used to populate the
        /// server-wide <c>HistoryServerCapabilities</c> flags.
        /// </summary>
        private async ValueTask<Historian.HistorianNodeCapabilities?> RollUpHistorianCapabilitiesAsync(
            CancellationToken cancellationToken)
        {
            ArrayOf<Historian.IHistorianProvider> providers =
                Historian.ServerHistorians.GetAll(m_host.Server);
            if (providers.Count == 0 && !m_historiansRolledUp)
            {
                return null;
            }
            // from now on the values follow the historians, also when the last one is removed.
            m_historiansRolledUp = true;

            var rolled = new Historian.HistorianNodeCapabilities
            {
                ReadRawData = false,
                ReadModifiedData = false,
                ReadAtTime = false,
                ReadProcessedData = false
            };
            bool readRawData = false;
            bool readModifiedData = false;
            bool readAtTime = false;
            bool readProcessedData = false;
            bool insertData = false;
            bool replaceData = false;
            bool updateData = false;
            bool deleteRaw = false;
            bool deleteAtTime = false;
            bool insertAnnotation = false;
            bool readEventHistory = false;
            bool insertEvent = false;
            bool replaceEvent = false;
            bool updateEvent = false;
            bool deleteEvent = false;
            bool readStructuredData = false;
            bool readModifiedStructuredData = false;
            bool readAtTimeStructuredData = false;
            bool insertStructuredData = false;
            bool replaceStructuredData = false;
            bool updateStructuredData = false;
            bool deleteStructuredData = false;
            uint maxReturnDataValues = 0;
            uint maxReturnEventValues = 0;
            bool serverTimestampSupported = false;
            bool portableResumeTokens = false;

            for (int providerIndex = 0;
                providerIndex < providers.Count;
                providerIndex++)
            {
                Historian.IHistorianProvider provider =
                    providers[providerIndex];
                Historian.HistorianNodeCapabilities caps;
                try
                {
                    caps = await provider.GetCapabilitiesAsync(NodeId.Null, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is NotSupportedException or
                        InvalidOperationException)
                {
                    m_logger.HistorianCapabilityRollupFailed(
                        provider.GetType().FullName ??
                        provider.GetType().Name,
                        exception);
                    continue;
                }

                bool hasData = provider is Historian.IHistorianDataProvider;
                bool hasModified =
                    provider is Historian.IHistorianModifiedProvider;
                bool hasAtTime =
                    provider is Historian.IHistorianAtTimeProvider ||
                    hasData;
                bool hasProcessed =
                    provider is Historian.IHistorianProcessedProvider ||
                    hasData;
                bool hasAnnotations =
                    provider is Historian.IHistorianAnnotationProvider;
                bool hasEvents =
                    provider is Historian.IHistorianEventProvider;
                bool hasStructured =
                    provider is Historian.IHistorianStructuredDataProvider;

                readRawData |= hasData && caps.ReadRawData;
                readModifiedData |= hasModified && caps.ReadModifiedData;
                readAtTime |= hasAtTime && caps.ReadAtTime;
                readProcessedData |= hasProcessed && caps.ReadProcessedData;
                insertData |= hasData && caps.InsertData;
                replaceData |= hasData && caps.ReplaceData;
                updateData |= hasData && caps.UpdateData;
                deleteRaw |= hasData && caps.DeleteRaw;
                deleteAtTime |= hasData && caps.DeleteAtTime;
                insertAnnotation |= hasAnnotations && caps.InsertAnnotation;
                readEventHistory |= hasEvents && caps.ReadEventHistory;
                insertEvent |= hasEvents && caps.InsertEvent;
                replaceEvent |= hasEvents && caps.ReplaceEvent;
                updateEvent |= hasEvents && caps.UpdateEvent;
                deleteEvent |= hasEvents && caps.DeleteEvent;
                readStructuredData |=
                    hasStructured && hasData && caps.ReadStructuredData;
                readModifiedStructuredData |=
                    hasStructured &&
                    hasModified &&
                    caps.ReadModifiedStructuredData;
                readAtTimeStructuredData |=
                    hasStructured &&
                    hasAtTime &&
                    caps.ReadAtTimeStructuredData;
                insertStructuredData |=
                    hasStructured && caps.InsertStructuredData;
                replaceStructuredData |=
                    hasStructured && caps.ReplaceStructuredData;
                updateStructuredData |=
                    hasStructured && caps.UpdateStructuredData;
                deleteStructuredData |=
                    hasStructured && caps.DeleteStructuredData;
                if ((hasData &&
                    (caps.ReadRawData ||
                        caps.ReadModifiedData ||
                        caps.ReadAtTime ||
                        caps.ReadProcessedData)) ||
                    (hasStructured &&
                        (caps.ReadStructuredData ||
                            caps.ReadModifiedStructuredData ||
                            caps.ReadAtTimeStructuredData)))
                {
                    maxReturnDataValues = MergeHistorianLimit(
                        maxReturnDataValues,
                        caps.MaxReturnDataValues);
                }
                if (hasEvents && caps.ReadEventHistory)
                {
                    maxReturnEventValues = MergeHistorianLimit(
                        maxReturnEventValues,
                        caps.MaxReturnEventValues);
                }
                serverTimestampSupported |=
                    (hasData || hasStructured) &&
                    caps.ServerTimestampSupported;
                portableResumeTokens |=
                    provider is Historian.IHistorianProviderIdentity &&
                    caps.PortableResumeTokens;
            }

            return rolled with
            {
                ReadRawData = readRawData,
                ReadModifiedData = readModifiedData,
                ReadAtTime = readAtTime,
                ReadProcessedData = readProcessedData,
                InsertData = insertData,
                ReplaceData = replaceData,
                UpdateData = updateData,
                DeleteRaw = deleteRaw,
                DeleteAtTime = deleteAtTime,
                InsertAnnotation = insertAnnotation,
                ReadEventHistory = readEventHistory,
                InsertEvent = insertEvent,
                ReplaceEvent = replaceEvent,
                UpdateEvent = updateEvent,
                DeleteEvent = deleteEvent,
                ReadStructuredData = readStructuredData,
                ReadModifiedStructuredData = readModifiedStructuredData,
                ReadAtTimeStructuredData = readAtTimeStructuredData,
                InsertStructuredData = insertStructuredData,
                ReplaceStructuredData = replaceStructuredData,
                UpdateStructuredData = updateStructuredData,
                DeleteStructuredData = deleteStructuredData,
                MaxReturnDataValues = maxReturnDataValues,
                MaxReturnEventValues = maxReturnEventValues,
                ServerTimestampSupported = serverTimestampSupported,
                PortableResumeTokens = portableResumeTokens
            };
        }

        private static uint MergeHistorianLimit(uint current, uint candidate)
        {
            if (candidate == 0)
            {
                return current;
            }
            return current == 0 ? candidate : Math.Min(current, candidate);
        }

        private readonly IServerNodeManagerHost m_host;
        private readonly ILogger m_logger;
        private HistoryServerCapabilitiesState? m_historyCapabilities;
        private bool m_historiansRolledUp;
        private List<string>? m_declaredServerProfiles;
    }
}
