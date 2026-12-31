// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Opc.Ua.Server.FileSystem;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Opc.Ua.XRegistry;
using Opc.Ua.XRegistry.Server;
using ClientSession = Opc.Ua.Client.ISession;

namespace Opc.Ua.OpenUsd.Tests
{
    /// <summary>
    /// Certificate-pinned loopback host using the real generated mount, immutable journal,
    /// and a grant scoped to the fixture's exact Group and asset definitions.
    /// </summary>
    internal sealed class StagedOpenUsdHost : IAsyncDisposable, IAsyncNodeManagerFactory,
        IOpenUsdHostedStageProvider, IXRegistryLocalGroupDomain, IXRegistryLocalPayloadDomain
    {
        /// <summary>
        /// Creates an isolated authority for the specified hosted stages.
        /// </summary>
        public StagedOpenUsdHost(ArrayOf<HostedStage> definitions, string? sampleScope = null)
        {
            m_definitions = definitions;
            m_sampleScope = sampleScope;
            m_directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "usd-fixture-" + Guid.NewGuid()));
            m_store = new FileXRegistryStateStore(s_registry, Path.Combine(m_directory.FullName, "state"),
                m_directory.FullName, ValidateCheckpoint);
        }

        /// <summary>
        /// The locked model namespaces provided by the native Registry owner.
        /// </summary>
        public ArrayOf<string> NamespacesUris => [Namespaces.OpenUSD, XRegistryWellKnown.XRegistryNamespaceUri];

        /// <summary>
        /// The sample manager, when the sample publishes its own closure and representations.
        /// </summary>
        public IAsyncNodeManagerFactory? SampleFactory { get; set; }

        /// <summary>
        /// Exposes the optional publication directory for discovery tests.
        /// </summary>
        public bool IncludePubSubTargets { get; init; }

        /// <summary>
        /// Adds fixture-specific representation bindings before the address space is mounted.
        /// </summary>
        public Action<ISystemContext, OpenUsdRepresentationState, OpenUsdStageState>? ConfigureRepresentation
        { get; set; }

        /// <summary>
        /// Source values exposed by the fixture's real HistoryRead service.
        /// </summary>
        public Dictionary<NodeId, DataValue> HistorySamples { get; } = [];

        /// <summary>
        /// The signed client Session, owned by this host.
        /// </summary>
        public ClientSession Session { get; private set; } = null!;

        /// <summary>
        /// The running owner, available after StartAsync.
        /// </summary>
        public XRegistryRegistrationNodeManager Owner { get; private set; } = null!;

        /// <summary>
        /// The generated mounted stages, in fixture order.
        /// </summary>
        public List<OpenUsdStageState> Stages { get; } = [];

        /// <summary>
        /// Starts and pins both ends of a real SignAndEncrypt Session.
        /// </summary>
        public async Task StartAsync(CancellationToken ct = default)
        {
            await InitializeAsync(ct).ConfigureAwait(false);
            m_host = new ServerFixture<StandardServer>(telemetry =>
            {
                var server = new StandardServer(telemetry);
                server.AddNodeManager(this);
                if (SampleFactory is { } sample)
                {
                    server.AddNodeManager(sample);
                }
                return server;
            })
            { AutoAccept = false, SecurityNone = false, ReuseCachedCertificates = true };
            m_host.StartupCancellationToken = ct;
            await m_host.StartAsync(m_directory.FullName).ConfigureAwait(false);
            m_client.UseSubscriptionEngineFactory(ClassicSubscriptionEngineFactory.Instance);
            await m_client.LoadClientConfigurationAsync(m_directory.FullName).ConfigureAwait(false);
            using Certificate serverCert = (await m_host.Config.SecurityConfiguration.FindApplicationCertificateAsync(
                SecurityPolicies.Basic256Sha256, false, m_telemetry, ct).ConfigureAwait(false))!;
            using Certificate clientCert = (await m_client.Config.SecurityConfiguration.FindApplicationCertificateAsync(
                SecurityPolicies.Basic256Sha256, false, m_telemetry, ct).ConfigureAwait(false))!;
            string trustedServer = serverCert.Thumbprint;
            string trustedClient = clientCert.Thumbprint;
            m_host.Config.CertificateManager!.AcceptError = (cert, error) =>
                error.StatusCode == StatusCodes.BadCertificateUntrusted && cert.Thumbprint == trustedClient;
            m_client.Config.SecurityConfiguration.AutoAcceptUntrustedCertificates = false;
            m_client.Config.CertificateManager!.AcceptError = (cert, error) =>
                error.StatusCode == StatusCodes.BadCertificateUntrusted && cert.Thumbprint == trustedServer;
            Session = await m_client.ConnectAsync(
                new Uri($"opc.tcp://localhost:{m_host.Port}"), SecurityPolicies.Basic256Sha256).ConfigureAwait(false);
            Assert.That(Session.ConfiguredEndpoint.Description.SecurityMode,
                Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
        }

        /// <summary>
        /// Initializes the isolated journal before this factory is mounted by a caller-owned server.
        /// </summary>
        public async Task InitializeAsync(CancellationToken ct = default)
        {
            await m_store.InitializeAsync(new XRegistryStateCheckpoint(
                new XRegistryStateRevision(s_registry, 0, Guid.NewGuid()), EncodeManifest(kManifestHeader),
                [], [new XRegistryCollectionAssignments(s_groups, [])]), ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Admits all assets and publishes the Stage closure through the same route as the staged samples.
        /// </summary>
        public async ValueTask PublishAsync(int stage, CancellationToken ct = default)
        {
            HostedStage definition = m_definitions[stage];
            await OpenUsdHostedStageBootstrap.PublishAsync(Mount(stage), definition.Root!,
                definition.Assets, [], ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Resolves an already committed file for post-publication negative fixture mutations.
        /// </summary>
        public async ValueTask<OpenUsdAssetState> FindAssetAsync(
            int stage, ServedAsset asset, bool logical = false, CancellationToken ct = default)
        {
            XRegistryLocalPayloadResult result = await Owner.AdmitLocalPayloadAsync(new XRegistryLocalPayloadRequest(
                Resources(stage), asset.Identifier, asset.MediaType, asset.Bytes)
            {
                DomainKind = (int)asset.Kind
            }, ct).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
            XRegistryLocalPayloadSelection selection = result.Selection!;
            return (OpenUsdAssetState)Owner.Find(logical ? selection.ResourceNodeId : selection.VersionNodeId)!;
        }

        /// <inheritdoc/>
        public OpenUsdHostedStageMount? FindMount(string scope)
        {
            return m_sampleScope is not null && m_sampleScope == scope ? Mount(0) : null;
        }

        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            INodeProviderContext server, ApplicationConfiguration configuration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Owner = new FixtureOwner(server, configuration, new XRegistryServerOptions
            {
                RegistryNamespaceUri = Namespaces.OpenUSD,
                RegistryId = kRegistryId,
                SpecVersion = kEdition,
                StateStore = m_store,
                RegistrationMount = new XRegistryRegistrationMount(NodeSource.FromFactory(CreateFacility),
                    new ExpandedNodeId(kArtifacts, Namespaces.OpenUSD),
                    ObjectTypeIds.OpenUsdArtifactRegistryType, ["usdassetgroups", "usdschemaplugingroups"])
                {
                    LocalGroupDomain = this,
                    LocalPayloadDomain = this
                }
            }, HistorySamples);
            return new ValueTask<IAsyncNodeManager>(Owner);
        }

        /// <inheritdoc/>
        public ValueTask<XRegistryLocalGroupGrant?> AuthorizeAsync(
            XRegistryStateRevision revision, XRegistryLocalGroupRequest request, CancellationToken ct)
        {
            return new(revision.Registry == s_registry && request.Collection == s_groups && GroupIndex(request) >= 0
                ? new XRegistryLocalGroupGrant(request.SourceIdentity, kRegistryId) : null);
        }

        /// <inheritdoc/>
        public ValueTask<XRegistryLocalPayloadGrant?> AuthorizeAsync(
            XRegistryStateRevision revision, XRegistryLocalPayloadRequest request, CancellationToken ct)
        {
            for (int i = 0; revision.Registry == s_registry && i < m_definitions.Count; i++)
            {
                if (request.Collection == Resources(i))
                {
                    foreach (ServedAsset asset in m_definitions[i].Assets)
                    {
                        if (asset.Identifier == request.SourceIdentity &&
                            asset.MediaType == request.ContentType &&
                            (int)asset.Kind == request.DomainKind &&
                            request.Content == asset.Bytes)
                        {
                            return new(new XRegistryLocalPayloadGrant(asset.Identifier, kRegistryId));
                        }
                    }
                }
            }
            return new((XRegistryLocalPayloadGrant?)null);
        }

        /// <inheritdoc/>
        public ByteString ComposeManifest(
            XRegistryStateCheckpoint current, XRegistryLocalGroupRequest request, XRegistryEntityKey group)
        {
            return AddRecord(current, GroupRecord(group));
        }

        /// <inheritdoc/>
        public ByteString ComposeManifest(
            XRegistryStateCheckpoint current, XRegistryLocalPayloadRequest request,
            XRegistryPayloadReference payload)
        {
            return AddRecord(current, PayloadRecord(payload));
        }

        /// <inheritdoc/>
        public bool MatchesManifest(
            XRegistryStateCheckpoint current, XRegistryLocalGroupRequest request, XRegistryEntityKey group)
        {
            return Records(current).Contains(GroupRecord(group), StringComparer.Ordinal);
        }

        /// <inheritdoc/>
        public bool MatchesManifest(
            XRegistryStateCheckpoint current, XRegistryLocalPayloadRequest request,
            XRegistryPayloadReference payload)
        {
            return Records(current).Contains(PayloadRecord(payload), StringComparer.Ordinal);
        }

        /// <inheritdoc/>
        XRegistryLocalGroupPlacement IXRegistryLocalGroupDomain.GetPlacement(XRegistryCollectionKey groups)
        {
            return new(ObjectTypeIds.OpenUsdAssetGroupType, [("usdassets", ObjectTypeIds.OpenUsdAssetCollectionType)]);
        }

        /// <inheritdoc/>
        XRegistryResourcePlacement IXRegistryLocalPayloadDomain.GetPlacement(XRegistryCollectionKey collection)
        {
            return XRegistryResourcePlacement.ForPayload(
                collection, ObjectTypeIds.OpenUsdAssetType, ObjectTypeIds.OpenUsdAssetVersionsType);
        }

        /// <inheritdoc/>
        public GroupState CreateGroup(
            ISystemContext context, GroupCollectionState parent, XRegistryLocalGroupRequest request)
        {
            OpenUsdAssetGroupState group = context.CreateInstanceOfOpenUsdAssetGroupType(parent);
            group.AssetContainerId!.Value = request.SourceIdentity;
            return group;
        }

        /// <inheritdoc/>
        public ResourceState CreateResource(
            ISystemContext context, NodeState parent, XRegistryLocalPayloadRequest request,
            XRegistryPayloadReference payload, ByteString committedBytes)
        {
            OpenUsdAssetState asset = context.CreateInstanceOfOpenUsdAssetType(parent);
            m_files.Add(UsdAssetDelivery.BindRegistryAssetFile(
                context, asset, request, payload, committedBytes, m_binder));
            return asset;
        }

        /// <inheritdoc/>
        public ResourceVersionsState CreateVersions(ISystemContext context, ResourceState logical)
        {
            var asset = (OpenUsdAssetState)logical;
            return asset.CreateOrReplaceVersions(context, context.CreateInstanceOfOpenUsdAssetVersionsType(asset));
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (Session is not null)
            {
                await Session.DisposeAsync().ConfigureAwait(false);
            }
            await m_client.DisposeAsync().ConfigureAwait(false);
            if (m_host is not null)
            {
                await m_host.StopAsync().ConfigureAwait(false);
            }
            foreach (IFileTypeBinding file in m_files)
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }
            m_store.Dispose();
            m_directory.Delete(recursive: true);
        }

        private NodeStateCollection CreateFacility(ISystemContext context)
        {
            ushort ns = context.NamespaceUris.GetIndexOrAppend(Namespaces.OpenUSD);
            NodeStateCollection nodes = new NodeStateCollection().AddOpcUaOpenUsd(context);
            OpenUsdRootState root = context.CreateInstanceOfOpenUsdRootType(null!, new QualifiedName("OpenUSD", ns));
            root.NodeId = new NodeId("TestFacility", ns);
            root.AddReference(ReferenceTypeIds.HasComponent, true, Opc.Ua.ObjectIds.Server);
            if (IncludePubSubTargets)
            {
                root.AddPubSubTargets(context);
            }
            OpenUsdArtifactRegistryState registry = root.CreateOrReplaceArtifacts(context,
                context.CreateInstanceOfOpenUsdArtifactRegistryType(root, new QualifiedName("Artifacts", ns)));
            registry.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            registry.RegistryId!.Value = kRegistryId;
            registry.SpecVersion!.Value = kEdition;
            registry.Epoch!.Value = 1u;
            registry.Xid!.Value = "/";
            FolderState directory = root.Representations!;
            FolderState stages = root.Stages!;
            for (int i = 0; i < m_definitions.Count; i++)
            {
                HostedStage definition = m_definitions[i];
                string suffix = i.ToString(CultureInfo.InvariantCulture);
                OpenUsdStageState stage = context.CreateInstanceOfOpenUsdStageType(
                    stages, new QualifiedName("Stage" + suffix, ns));
                stage.ReferenceTypeId = ReferenceTypeIds.Organizes;
                stages.AddChild(stage);
                stage.RootLayerIdentifier!.Value = definition.Root ?? string.Empty;
                if (definition.HasAssets)
                {
                    FolderState view = context.CreateInstanceOfFolderType(stage, new QualifiedName("Assets", ns));
                    view.ReferenceTypeId = ReferenceTypeIds.HasComponent;
                    stage.CreateOrReplaceAssets(context, view);
                }
                ServedAsset? rootLayer = definition.Assets.ToList().Find(asset => asset.Identifier == definition.Root);
                if (rootLayer is not null)
                {
                    using var digest = System.Security.Cryptography.IncrementalHash.CreateHash(
                        System.Security.Cryptography.HashAlgorithmName.SHA256);
                    digest.AppendData(rootLayer.Bytes.ToArray());
                    stage.AddRootLayerDigest(context).RootLayerDigest!.Value =
                        ByteString.From(digest.GetHashAndReset());
                    stage.AddRootLayerDigestAlgorithm(context).RootLayerDigestAlgorithm!.Value =
                        OpenUsdDigestAlgorithmEnum.Sha256;
                }
                Stages.Add(stage);
                if (m_sampleScope is null)
                {
                    var owner = new BaseObjectState(root)
                    {
                        BrowseName = new QualifiedName("Owner" + suffix, ns),
                        SymbolicName = "Owner" + suffix,
                        TypeDefinitionId = Opc.Ua.ObjectTypeIds.BaseObjectType,
                        ReferenceTypeId = ReferenceTypeIds.HasComponent
                    };
                    root.AddChild(owner);
                    OpenUsdRepresentationState rep = context.CreateRepresentation(owner, NodeId.Null, "/Fixture", ns);
                    m_representations.Add(rep);
                }
            }
            context.AssignInstanceChildNodeIds(root);
            NodeId previous = registry.NodeId;
            registry.NodeId = new NodeId(kArtifacts, ns);
            context.AssignInstanceChildNodeIds(registry, previous, root);
            for (int i = 0; i < m_representations.Count; i++)
            {
                OpenUsdRepresentationState rep = m_representations[i];
                rep.Stage!.Value = m_definitions[i].Root is null ? NodeId.Null : Stages[i].NodeId;
                ConfigureRepresentation?.Invoke(context, rep, Stages[i]);
                rep.RegisterInDiscovery(directory);
            }
            m_files.Add(m_binder.Bind(registry.Capabilities!, context,
                EncodeManifest("""{"specversions":["1.0.0"],"mutable":[]}""")));
            m_files.Add(m_binder.Bind(registry.Model!, context, EncodeManifest(
                """{"groups":{"usdassetgroups":{},"usdschemaplugingroups":{}}}""")));
            nodes.Add(root);
            return nodes;
        }

        private void ValidateCheckpoint(XRegistryStateCheckpoint checkpoint)
        {
            var expected = new HashSet<string>(StringComparer.Ordinal) { kManifestHeader };
            foreach (XRegistryCollectionAssignments table in checkpoint.AllocationCollections)
            {
                if (table.Collection == s_groups)
                {
                    foreach (XRegistrySourceAssignment row in table.Assignments)
                    {
                        int index = GroupIndex(new XRegistryLocalGroupRequest(s_groups, row.AuthorityKey));
                        if (index < 0 || GroupName(index) != row.Identifier)
                        {
                            throw new InvalidDataException("A Group is outside the fixture grant.");
                        }
                        expected.Add(GroupRecord(Resources(index).Owner));
                    }
                }
            }
            foreach (XRegistryPayloadReference payload in checkpoint.Payloads)
            {
                expected.Add(PayloadRecord(payload));
            }
            string[] records = Records(checkpoint);
            if (records.Length != expected.Count || !expected.SetEquals(records))
            {
                throw new InvalidDataException("The selected fixture checkpoint does not match the mounted records.");
            }
        }

        private int GroupIndex(XRegistryLocalGroupRequest request)
        {
            for (int i = 0; i < m_definitions.Count; i++)
            {
                if (GroupName(i) == request.SourceIdentity)
                {
                    return i;
                }
            }
            return -1;
        }

        private OpenUsdHostedStageMount Mount(int index)
        {
            return new(Owner, Stages[index], new XRegistryLocalGroupRequest(s_groups, GroupName(index)));
        }

        private string GroupName(int index)
        {
            return index == 0 && m_sampleScope is not null
                ? m_sampleScope
                : "fixture-" + index.ToString(CultureInfo.InvariantCulture);
        }

        private XRegistryCollectionKey Resources(int index)
        {
            return XRegistryCollectionKey.ForResources(
                    XRegistryEntityKey.CreateGroup(s_groups, GroupName(index)), "usdassets");
        }

        private static string GroupRecord(XRegistryEntityKey group)
        {
            return "group\t" + group.Xid;
        }

        private static string PayloadRecord(XRegistryPayloadReference payload)
        {
            return "payload\t" + payload.Version.Xid;
        }

        private static ByteString EncodeManifest(string text)
        {
            return ByteString.From(Encoding.UTF8.GetBytes(text));
        }

        private static string[] Records(XRegistryStateCheckpoint checkpoint)
        {
            return Encoding.UTF8.GetString(checkpoint.Manifest.Span.ToArray()).Split('\n');
        }

        private static ByteString AddRecord(XRegistryStateCheckpoint checkpoint, string record)
        {
            return EncodeManifest(string.Join("\n", Records(checkpoint)) + "\n" + record);
        }

        private sealed class FixtureOwner(
            INodeProviderContext server, ApplicationConfiguration configuration,
            XRegistryServerOptions options, Dictionary<NodeId, DataValue> samples) :
            XRegistryRegistrationNodeManager(server, configuration, options)
        {
            protected override bool TryHandleHistoryRead(
                ISystemContext context, NodeState source, HistoryReadDetails details,
                TimestampsToReturn timestampsToReturn, bool releaseContinuationPoints,
                HistoryReadValueId nodeToRead, HistoryReadResult result, out ServiceResult status)
            {
                if (!releaseContinuationPoints &&
                    details is ReadRawModifiedDetails { IsReadModified: false } range &&
                    samples.TryGetValue(source.NodeId, out DataValue sample))
                {
                    result.HistoryData = new ExtensionObject(new HistoryData
                    {
                        DataValues = range.StartTime <= sample.SourceTimestamp &&
                            sample.SourceTimestamp <= range.EndTime
                            ? [sample] : []
                    });
                    status = ServiceResult.Good;
                    return true;
                }
                return base.TryHandleHistoryRead(context, source, details, timestampsToReturn,
                    releaseContinuationPoints, nodeToRead, result, out status);
            }
        }

        private const string kRegistryId = "urn:test:staged-openusd";
        private const string kArtifacts = "TestArtifacts";
        private const string kManifestHeader = "fixture/1";
        private const string kEdition = "1.0.0";
        private static readonly XRegistryEntityKey s_registry = XRegistryEntityKey.CreateRegistry(kRegistryId);

        private static readonly XRegistryCollectionKey s_groups = XRegistryCollectionKey.ForGroups(s_registry,
            "usdassetgroups");

        private readonly ITelemetryContext m_telemetry = NUnitTelemetryContext.Create();
        private readonly ClientFixture m_client = new(NUnitTelemetryContext.Create());
        private ServerFixture<StandardServer>? m_host;
        private readonly DirectoryInfo m_directory;
        private readonly FileXRegistryStateStore m_store;
        private readonly ArrayOf<HostedStage> m_definitions;
        private readonly string? m_sampleScope;
        private readonly FileTypeBinder m_binder = new();
        private readonly List<IFileTypeBinding> m_files = [];
        private readonly List<OpenUsdRepresentationState> m_representations = [];
    }

    /// <summary>
    /// Exact assets and advertisement state authorized for one test Stage.
    /// </summary>
    internal sealed record HostedStage(string? Root, ArrayOf<ServedAsset> Assets, bool HasAssets = true);
}
