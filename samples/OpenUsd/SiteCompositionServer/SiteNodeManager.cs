// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Opc.Ua;
using Opc.Ua.OpenUsd;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.NodeManager;
using Opc.Ua.XRegistry;

namespace SiteComposition
{
    /// <summary>
    /// Runtime options for the site composition sample.
    /// </summary>
    public sealed class SiteCompositionOptions
    {
        /// <summary>
        /// Gets or sets the endpoint of the server that owns the pumps.
        /// </summary>
        public string? PumpServerEndpointUrl { get; set; }

        /// <summary>
        /// Application URI of the server that owns the selected pump.
        /// </summary>
        public string? PumpServerUri { get; set; }

        /// <summary>
        /// Exact URI-qualified identifier of the pump to compose.
        /// </summary>
        public ExpandedNodeId PumpComponentId { get; set; }

        /// <summary>
        /// Gets or sets the endpoint of the server that owns the generator sets.
        /// </summary>
        public string? GeneratorServerEndpointUrl { get; set; }

        /// <summary>
        /// Application URI of the server that owns the selected generating set.
        /// </summary>
        public string? GeneratorServerUri { get; set; }

        /// <summary>
        /// Exact URI-qualified identifier of the generating set to compose.
        /// </summary>
        public ExpandedNodeId GeneratorComponentId { get; set; }
    }

    /// <summary>
    /// A supervisory node manager that owns no devices and composes the machines of
    /// other servers into a single scene.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the SCADA-level counterpart to a device server. It publishes a site
    /// stage - ground, buildings, lighting and a control-room camera - and declares
    /// one cross-server component binding per explicitly identified device. A connector
    /// with federation enabled verifies the owner and selects just that device's representation.
    /// </para>
    /// <para>
    /// Nothing is mirrored. The site server never proxies a subordinate's address
    /// space; it only says where the machines are and lets the connector talk to
    /// each owner directly, so there is no cache to invalidate and no second copy of
    /// the truth.
    /// </para>
    /// </remarks>
    public sealed partial class SiteNodeManager : FluentNodeManagerBase
    {
        private const string SiteRootLayerIdentifier = "Site.usda";
        private const string SitePrimPath = "/Site";
        private const string PumpHallPrimPath = "/Site/PumpHall";
        private const string PowerhousePrimPath = "/Site/Powerhouse";

        private static readonly Guid s_pumpComponentId =
            new("b41d7e20-0001-4f52-9a63-1c7d8e0b5a01");

        private static readonly Guid s_generatorComponentId =
            new("b41d7e20-0002-4f52-9a63-1c7d8e0b5a02");

        private readonly SiteCompositionOptions m_options;
        private readonly ILogger m_log;
        private OpenUsdRootState? m_openUsdRoot;
        private OpenUsdStageState? m_siteStage;
        private FolderState? m_areas;

#if OPENUSD_STAGED_REGISTRY
        /// <summary>
        /// Gets the sample's explicitly configured native Registry mount provider.
        /// </summary>
        internal IOpenUsdHostedStageProvider? OpenUsdMounts { get; init; }
#endif

        /// <summary>
        /// Initialises a new <see cref="SiteNodeManager"/>.
        /// </summary>
        /// <param name="server">The server the manager belongs to.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="options">Sample options naming the subordinate servers.</param>
        public SiteNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            IOptions<SiteCompositionOptions>? options = null)
            : base(
                server, configuration, Namespaces.Site,
                Opc.Ua.OpenUsd.Namespaces.OpenUSD, Opc.Ua.XRegistry.Namespaces.xRegistry)
        {
            m_options = options?.Value ?? new SiteCompositionOptions();
            m_log = server.Telemetry.CreateLogger<SiteNodeManager>();
        }

        /// <summary>
        /// Gets the namespace index this sample's instances live in.
        /// </summary>
        private ushort SiteNamespaceIndex => NamespaceIndexes[0];

        /// <inheritdoc/>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
#if !OPENUSD_STAGED_REGISTRY
            definition.AddNodes(CreatePredefinedNodes);
#endif
        }

#if !OPENUSD_STAGED_REGISTRY
        private static NodeStateCollection CreatePredefinedNodes(ISystemContext context)
        {
            var nodes = new NodeStateCollection();
            nodes.AddOpcUaXRegistry(context);
            nodes.AddOpcUaOpenUsd(context);
            return nodes;
        }
#endif

        /// <inheritdoc/>
        protected override async ValueTask ConfigureAsync(
            INodeManagerBuilder builder,
            CancellationToken cancellationToken)
        {
            MaterialiseSiteTopology(builder);
            await MaterialiseOpenUsdFacilityAsync(cancellationToken).ConfigureAwait(false);
            await MaterialiseCrossServerCompositionAsync(cancellationToken).ConfigureAwait(false);

#if !OPENUSD_STAGED_REGISTRY
            await LinkOpenUsdRootToServerAsync(cancellationToken).ConfigureAwait(false);
#endif

            m_log.SiteAddressSpaceReady(
                m_options.PumpServerEndpointUrl ?? "(none)",
                m_options.GeneratorServerEndpointUrl ?? "(none)");
        }

        /// <summary>
        /// Creates a small browsable site hierarchy, so the supervisory server is a
        /// real server rather than a bare stage host.
        /// </summary>
        /// <param name="builder">The fluent builder staging the site subtree.</param>
        private void MaterialiseSiteTopology(INodeManagerBuilder builder)
        {
            var areas = new FolderState(null)
            {
                SymbolicName = "Site",
                BrowseName = new QualifiedName("Site", SiteNamespaceIndex),
                DisplayName = new LocalizedText("Site"),
                TypeDefinitionId = Opc.Ua.ObjectTypeIds.FolderType,
                NodeId = new NodeId("Site", SiteNamespaceIndex),
                EventNotifier = EventNotifiers.None,
            };

            AddArea(areas, "PumpHall", "Pump Hall", m_options.PumpServerEndpointUrl);
            AddArea(areas, "Powerhouse", "Powerhouse", m_options.GeneratorServerEndpointUrl);

            // Staging assigns the child NodeIds through this manager's own
            // New(...) factory and organises the folder under Objects.
            m_areas = builder.Add(areas).Node;
        }

        /// <summary>
        /// Adds one area object recording which server owns the machines in it.
        /// </summary>
        /// <param name="parent">The site folder.</param>
        /// <param name="name">Area browse name.</param>
        /// <param name="displayName">Area display name.</param>
        /// <param name="endpointUrl">Endpoint of the server that owns the area.</param>
        private void AddArea(FolderState parent, string name, string displayName, string? endpointUrl)
        {
            var area = new BaseObjectState(parent)
            {
                SymbolicName = name,
                BrowseName = new QualifiedName(name, SiteNamespaceIndex),
                DisplayName = new LocalizedText(displayName),
                TypeDefinitionId = Opc.Ua.ObjectTypeIds.BaseObjectType,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
            };
            parent.AddChild(area);

            // The generic variable states are abstract in this stack, so the concrete
            // carrier is the non-generic one with a Variant value.
            var source = new BaseDataVariableState(area)
            {
                SymbolicName = "SourceServer",
                BrowseName = new QualifiedName("SourceServer", SiteNamespaceIndex),
                DisplayName = new LocalizedText("SourceServer"),
                TypeDefinitionId = Opc.Ua.VariableTypeIds.PropertyType,
                ReferenceTypeId = ReferenceTypeIds.HasProperty,
                DataType = Opc.Ua.Types.DataTypeIds.String,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = Variant.From(endpointUrl ?? string.Empty),
            };
            area.AddChild(source);        }

        /// <summary>
        /// Declares one cross-server component binding per configured device.
        /// </summary>
        /// <remarks>
        /// The binding names the owning application and component Object; the endpoint
        /// is only a connection hint. The base site shell is independent of federation.
        /// </remarks>
        private async ValueTask MaterialiseCrossServerCompositionAsync(
            CancellationToken cancellationToken)
        {
            if (m_siteStage == null || m_areas == null)
            {
                return;
            }
            ushort ns = (ushort)Context.NamespaceUris.GetIndex(Opc.Ua.OpenUsd.Namespaces.OpenUSD);

            OpenUsdRepresentationState site = SystemContext.CreateRepresentation(
                m_areas, m_siteStage.NodeId, SitePrimPath, ns);

            AddSubordinate(site, ns, "PumpHall", s_pumpComponentId, PumpHallPrimPath,
                m_options.PumpServerUri, m_options.PumpComponentId, m_options.PumpServerEndpointUrl);
            AddSubordinate(site, ns, "Powerhouse", s_generatorComponentId, PowerhousePrimPath,
                m_options.GeneratorServerUri, m_options.GeneratorComponentId, m_options.GeneratorServerEndpointUrl);

#if !OPENUSD_STAGED_REGISTRY
            if (m_openUsdRoot?.Representations is FolderState registry)
            {
                site.RegisterInDiscovery(registry);
            }
#endif

            // The representation is built after its owner was registered, so it has
            // to register its own subtree - otherwise it browses from nowhere and a
            // connector reports that the server publishes no representation at all.
            SystemContext.AssignInstanceChildNodeIds(site);
            await AddressSpace.AddNodeAsync(site, cancellationToken)
                .ConfigureAwait(false);
#if OPENUSD_STAGED_REGISTRY
            if (m_openUsdRoot?.Representations is FolderState registry)
            {
                await AddressSpace.AddReferenceAsync(site.NodeId, ReferenceTypeIds.Organizes, true, registry.NodeId,
                    cancellationToken).ConfigureAwait(false);
            }
#endif
        }

        /// <summary>
        /// Declares one subordinate server as a component of the site.
        /// </summary>
        /// <param name="site">The site representation.</param>
        /// <param name="ns">OpenUSD namespace index.</param>
        /// <param name="name">Binding name.</param>
        /// <param name="definitionId">Stable binding definition id.</param>
        /// <param name="primPath">Scope the subordinate's machines land in.</param>
        /// <param name="serverUri">Application URI of the owning server.</param>
        /// <param name="componentId">URI-qualified identifier of the concrete device.</param>
        /// <param name="endpointUrl">Optional connection hint.</param>
        private void AddSubordinate(
            OpenUsdRepresentationState site,
            ushort ns,
            string name,
            Guid definitionId,
            string primPath,
            string? serverUri,
            ExpandedNodeId componentId,
            string? endpointUrl)
        {
            if (string.IsNullOrEmpty(serverUri) && componentId.IsNull && string.IsNullOrEmpty(endpointUrl))
            {
                return;
            }
            if (!Uri.TryCreate(serverUri, UriKind.Absolute, out _) || componentId.IsNull ||
                string.IsNullOrEmpty(componentId.NamespaceUri) || componentId.ServerIndex != 0)
            {
                throw new InvalidOperationException("Site federation requires an exact application URI and Object ID.");
            }
            site.AddComponentBinding(
                SystemContext,
                ns,
                name,
                componentId,
                definitionId,
                OpenUsdCardinalityEnum.One,
                OpenUsdCompositionArcEnum.Child,
                primPath,
                componentServerUri: serverUri,
                componentEndpointUrl: endpointUrl);
        }

        /// <summary>
        /// Creates the well-known OpenUSD facility and the site stage.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        private async ValueTask MaterialiseOpenUsdFacilityAsync(CancellationToken cancellationToken)
        {
            try
            {
#if OPENUSD_STAGED_REGISTRY
                (m_openUsdRoot, m_siteStage) = await OpenUsdHostedStageBootstrap.PublishAsync(
                    OpenUsdMounts, "site", SiteRootLayerIdentifier, LoadServedAssets(), [], cancellationToken)
                    .ConfigureAwait(false);
#else
                ushort ns = (ushort)Context.NamespaceUris.GetIndex(Opc.Ua.OpenUsd.Namespaces.OpenUSD);

                OpenUsdRootState root = SystemContext.CreateInstanceOfOpenUsdRootType(
                    null!, new QualifiedName("OpenUSD", ns));
                root.NodeId = new NodeId("OpenUSD", ns);

                FolderState stages = root.Stages ?? root.CreateOrReplaceStages(SystemContext, null!);
                _ = root.Representations ?? root.CreateOrReplaceRepresentations(SystemContext, null!);

                m_siteStage = SystemContext.CreateInstanceOfOpenUsdStageType(
                    stages, new QualifiedName("SiteStage", ns));
                m_siteStage.ReferenceTypeId = ReferenceTypeIds.Organizes;
                stages.AddChild(m_siteStage);
                m_siteStage.CreateOrReplaceRootLayerIdentifier(SystemContext, null!)
                    .Value = SiteRootLayerIdentifier;

                List<ServedAsset> served = LoadServedAssets();
                byte[] rootLayerBytes = served
                    .Find(a => a.Kind == OpenUsdAssetKindEnum.RootLayer)!.Bytes;
                byte[] digest;
#pragma warning disable CA1850 // Prefer static HashData (net48/netstandard2.0 compatibility)
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    digest = sha.ComputeHash(rootLayerBytes);
                }
#pragma warning restore CA1850
                m_siteStage.CreateOrReplaceRootLayerDigest(SystemContext, null!)
                    .Value = (ByteString)digest;
                m_siteStage.CreateOrReplaceRootLayerDigestAlgorithm(SystemContext, null!)
                    .Value = OpenUsdDigestAlgorithmEnum.Sha256;

                root.AddReference(ReferenceTypeIds.HasComponent, true, Opc.Ua.ObjectIds.Server);
                UsdAssetDelivery.AttachStageAssets(SystemContext, m_siteStage, ns, served, "site");

                SystemContext.AssignInstanceChildNodeIds(root);
                await AddressSpace.AddNodeAsync(root, cancellationToken)
                    .ConfigureAwait(false);
                m_openUsdRoot = root;
#endif
            }
            catch (Exception ex)
            {
                m_siteStage = null;
                m_openUsdRoot = null;
                m_log.OpenUsdFacilityFailed(ex);
            }
        }

        /// <summary>
        /// Loads the site shell layer this server serves.
        /// </summary>
        /// <returns>The served asset closure.</returns>
        /// <remarks>
        /// Only the site shell. The machine geometry belongs to the subordinate
        /// servers, which serve their own component assets to the same connector.
        /// </remarks>
        private static List<ServedAsset> LoadServedAssets()
        {
            return
            [
                new ServedAsset("Site.usda", OpenUsdAssetKindEnum.RootLayer, ReadEmbeddedAsset("Site.usda")),
            ];
        }

        /// <summary>
        /// Reads one embedded USD layer.
        /// </summary>
        /// <param name="resourceName">Logical resource name.</param>
        /// <returns>The layer bytes, or an empty array when absent.</returns>
        private static byte[] ReadEmbeddedAsset(string resourceName)
        {
            using Stream? s = typeof(SiteNodeManager).Assembly.GetManifestResourceStream(resourceName);
            if (s == null)
            {
                return [];
            }
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

#if !OPENUSD_STAGED_REGISTRY
        /// <summary>
        /// Makes the OpenUSD facility browsable from the Server Object.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        private async ValueTask LinkOpenUsdRootToServerAsync(CancellationToken cancellationToken)
        {
            if (m_openUsdRoot == null)
            {
                return;
            }
            await AddressSpace.AddReferenceAsync(
                Opc.Ua.ObjectIds.Server,
                ReferenceTypeIds.HasComponent,
                false,
                m_openUsdRoot.NodeId,
                cancellationToken).ConfigureAwait(false);
        }
#endif

    }


    /// <summary>
    /// Namespaces this sample owns.
    /// </summary>
    internal static class Namespaces
    {
        /// <summary>
        /// The site composition sample instance namespace.
        /// </summary>
        public const string Site = "http://opcfoundation.org/UA/Samples/SiteComposition/";
    }

    /// <summary>
    /// Creates the <see cref="SiteNodeManager"/> for the DI hosting pipeline.
    /// </summary>
    public sealed class SiteNodeManagerFactory : IAsyncNodeManagerFactory
    {
        private readonly IOptions<SiteCompositionOptions>? m_options;
#if OPENUSD_STAGED_REGISTRY
        private readonly IOpenUsdHostedStageProvider? m_openUsdMounts;
#endif

        /// <summary>
        /// Initialises a factory without options.
        /// </summary>
        public SiteNodeManagerFactory()
        {
        }

        /// <summary>
        /// Initialises a factory with sample options.
        /// </summary>
        /// <param name="options">Sample options.</param>
#if OPENUSD_STAGED_REGISTRY
        /// <param name="openUsdMounts">Explicit host Registry mounts for staged asset delivery.</param>
        public SiteNodeManagerFactory(
            IOptions<SiteCompositionOptions>? options, IOpenUsdHostedStageProvider? openUsdMounts = null)
#else
        public SiteNodeManagerFactory(IOptions<SiteCompositionOptions>? options)
#endif
        {
            m_options = options;
#if OPENUSD_STAGED_REGISTRY
            m_openUsdMounts = openUsdMounts;
#endif
        }

        /// <inheritdoc/>
        public ArrayOf<string> NamespacesUris => new string[]
        {
            Namespaces.Site,
            Opc.Ua.OpenUsd.Namespaces.OpenUSD,
            Opc.Ua.XRegistry.Namespaces.xRegistry,
        }.ToArrayOf();

        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
#pragma warning disable CA2000 // ownership transferred to server
#if OPENUSD_STAGED_REGISTRY
            IAsyncNodeManager nodeManager = new SiteNodeManager(server, configuration, m_options)
            {
                OpenUsdMounts = m_openUsdMounts
            };
#else
            IAsyncNodeManager nodeManager = new SiteNodeManager(server, configuration, m_options);
#endif
#pragma warning restore CA2000
            return new ValueTask<IAsyncNodeManager>(nodeManager);
        }
    }

    /// <summary>
    /// Event id offsets for the site composition server.
    /// </summary>
    /// <remarks>
    /// Each per-file <c>&lt;ClassName&gt;Log</c> class allocates its event ids relative
    /// to the offset constant below, using <c>offset + &lt;zero-based message index&gt;</c>,
    /// so two files cannot silently claim the same id.
    /// </remarks>
    internal static class SiteCompositionServerEventIds
    {
        /// <summary>
        /// Offset for messages raised by <see cref="SiteNodeManager"/>.
        /// </summary>
        public const int SiteNodeManager = 0;
    }

    /// <summary>
    /// Source-generated log messages for <see cref="SiteNodeManager"/>.
    /// </summary>
    internal static partial class SiteNodeManagerLog
    {
        [LoggerMessage(
            EventId = SiteCompositionServerEventIds.SiteNodeManager + 0,
            Level = LogLevel.Information,
            Message = "Site composition ready. Pump server: {PumpServer}. Generator server: {GeneratorServer}.")]
        public static partial void SiteAddressSpaceReady(
            this ILogger logger, string pumpServer, string generatorServer);

        [LoggerMessage(
            EventId = SiteCompositionServerEventIds.SiteNodeManager + 1,
            Level = LogLevel.Error,
            Message = "Failed to materialise the OpenUSD facility.")]
        public static partial void OpenUsdFacilityFailed(this ILogger logger, Exception exception);
    }
}
