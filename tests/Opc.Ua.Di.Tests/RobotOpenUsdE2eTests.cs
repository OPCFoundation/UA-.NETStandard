// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.Subscriptions;
using Opc.Ua.Client.Subscriptions.Streaming;
using Opc.Ua.Gpos;
using Opc.Ua.OpenUsd.Client;
using Opc.Ua.OpenUsd.Tests;
using Opc.Ua.Positioning;
using Opc.Ua.Positioning.Client;
using Opc.Ua.Positioning.Server.Hosting;
using Opc.Ua.Robotics.Server;
using Robotics;
using StreamingMonitoredItemOptions =
    Opc.Ua.Client.Subscriptions.MonitoredItems.MonitoredItemOptions;

namespace Opc.Ua.Di.Tests
{
    /// <summary>
    /// End-to-end validation of the draft OPC UA — OpenUSD Bindings companion
    /// specification against the MinimalRobotServer. Starts the robotics
    /// server via the generic host, connects a signed client session, discovers the
    /// OpenUsdRepresentation AddIns (a MotionDeviceSystem "RobotCell" of two 6-axis
    /// robots composed recursively of their axes), subscribes to the bound Axis
    /// positions, and drives the SAME generic <see cref="OpenUsdConnector"/> used by
    /// the pump sample into a <see cref="MockUsdSink"/> — proving the connector needs
    /// no robot-specific code. Asserts per-axis articulation, nested composition
    /// (system → devices → axes), robot references, static grippers, a safety
    /// visual and fail-closed speed-override dispatch.
    /// </summary>
    [TestFixture]
    [Category("Robotics")]
    [Category("OpenUsd")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class RobotOpenUsdE2eTests
    {
        private ITelemetryContext m_telemetry = null!;
        private IHost? m_host;
        private StagedOpenUsdHost? m_mount;
        private ISession? m_session;
        private ISession? m_viewerSession;
        private string? m_pkiRoot;
        private ApplicationConfiguration m_clientConfig = null!;

        private const string CellPrim = "/Cell";
        private const string R1Prim = "/Cell/Robots/R1";
        private const string R2Prim = "/Cell/Robots/R2";
        private const string ToolSuffix = "/Base/J1/J2/J3/J4/J5/J6/Flange/Tool";

        private static int GetFreeTcpPort()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_telemetry = DefaultTelemetry.Create(b => b.SetMinimumLevel(LogLevel.Warning));

            int port = GetFreeTcpPort();
            string serverUrl = $"opc.tcp://localhost:{port}/MinimalRobotServer";
            string pkiRoot = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "RobotOpenUsdE2e", System.IO.Path.GetRandomFileName());
            m_pkiRoot = pkiRoot;

            HostApplicationBuilder hostBuilder = Host.CreateApplicationBuilder();
            hostBuilder.Logging.ClearProviders();
            hostBuilder.Logging.AddConsole();
            hostBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
            hostBuilder.Services.AddOptions<global::Robotics.MobileRobotPositionOptions>();
            hostBuilder.Services.AddSingleton<global::Robotics.RobotPositioningScenario>();
            hostBuilder.Services.AddSingleton<global::Robotics.CellChoreographer>();
            m_mount = await DiOpenUsdMounts.CreateRobotAsync().ConfigureAwait(false);
            IPositioningServerBuilder positioning = hostBuilder.Services
                .AddOpcUa()
                .AddServer(o =>
                {
                    o.ApplicationName = "RobotOpenUsdE2eServer";
                    o.ApplicationUri = "urn:localhost:OPCFoundation:RobotOpenUsdE2eServer";
                    o.PkiRoot = System.IO.Path.Combine(pkiRoot, "server");
                    o.AutoAcceptUntrustedCertificates = true;
                    o.IncludeUnsecurePolicyNone = false;
                    o.EndpointUrls.Add(serverUrl);
                    o.UserTokenPolicies.Add(new Opc.Ua.Server.Hosting.OpcUaUserTokenPolicy
                    {
                        TokenType = UserTokenType.Anonymous
                    });
                    o.UserTokenPolicies.Add(new Opc.Ua.Server.Hosting.OpcUaUserTokenPolicy
                    {
                        TokenType = UserTokenType.UserName
                    });
                })
                .AddDiOpenUsdMount(m_mount)
                .AddIdentityAuthenticator<PumpOpenUsdE2eTests.TestUserAuthenticator>()
                .AddRobotics()
                .AddRoboticsModel<global::Robotics.OpenUsdModelProvider>()
                .AddRoboticsModel<global::Robotics.RslModelProvider>()
                .AddRoboticsModel<global::Robotics.GposModelProvider>()
                .ConfigureRobotics<global::Robotics.RobotCell>()
                .ConfigureRobotics(async context =>
                    await context.GetRequiredService<IPositioningPostSetupRunner>()
                        .RunAsync(context.Manager, context.CancellationToken).ConfigureAwait(false))
                .AddPositioningFor<RoboticsNodeManager>();
            positioning
                .AddGeoLocationProvider<global::Robotics.MobileRobotPositionProvider>()
                .ConfigurePositioningFor<RoboticsNodeManager>(
                    context => global::Robotics.RobotCell.GetForManager(context.Manager)
                        .ConfigurePositioningAsync(context));
            m_host = hostBuilder.Build();
            await m_host.StartAsync().ConfigureAwait(false);

            m_clientConfig = new ApplicationConfiguration(m_telemetry)
            {
                ApplicationName = "RobotOpenUsdE2eClient",
                ApplicationUri = "urn:localhost:OPCFoundation:RobotOpenUsdE2eClient",
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = System.IO.Path.Combine(pkiRoot, "own"),
                        SubjectName = "CN=RobotOpenUsdE2eClient, O=OPC Foundation"
                    },
                    TrustedIssuerCertificates = new CertificateTrustList
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = System.IO.Path.Combine(pkiRoot, "issuer")
                    },
                    TrustedPeerCertificates = new CertificateTrustList
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = System.IO.Path.Combine(pkiRoot, "trusted")
                    },
                    RejectedCertificateStore = new CertificateTrustList
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = System.IO.Path.Combine(pkiRoot, "rejected")
                    },
                    AutoAcceptUntrustedCertificates = true
                },
                TransportQuotas = new TransportQuotas { MaxMessageSize = 4 * 1024 * 1024 },
                ClientConfiguration = new ClientConfiguration(),
                ServerConfiguration = new ServerConfiguration()
            };
            await m_clientConfig.ValidateAsync(ApplicationType.Client).ConfigureAwait(false);

            var appInstance = new Configuration.ApplicationInstance(m_clientConfig, m_telemetry);
            await appInstance.CheckApplicationInstanceCertificatesAsync(true).ConfigureAwait(false);

            m_clientConfig.CertificateManager ??= CertificateManagerFactory.Create(
                m_clientConfig.SecurityConfiguration, m_telemetry);
            EndpointDescription? endpointDescription = await SelectSignedEndpointAsync(serverUrl).ConfigureAwait(false);
            Assert.That(endpointDescription, Is.Not.Null, "Server endpoint did not become available.");

            var endpoint = new ConfiguredEndpoint(
                null, endpointDescription!, EndpointConfiguration.Create(m_clientConfig));
            var sessionFactory = new DefaultSessionFactory(m_telemetry);
            m_session = await sessionFactory.CreateAsync(
                m_clientConfig, endpoint, updateBeforeConnect: false,
                sessionName: "RobotOpenUsdE2e", sessionTimeout: 60000,
                identity: new UserIdentity(PumpOpenUsdE2eTests.TestUserAuthenticator.UserName,
                    System.Text.Encoding.UTF8.GetBytes(PumpOpenUsdE2eTests.TestUserAuthenticator.Password)),
                preferredLocales: default, ct: CancellationToken.None).ConfigureAwait(false);
            m_viewerSession = await sessionFactory.CreateAsync(
                m_clientConfig, endpoint, updateBeforeConnect: false,
                sessionName: "RobotOpenUsdE2eViewer", sessionTimeout: 60000,
                identity: new UserIdentity(new AnonymousIdentityToken()),
                preferredLocales: default, ct: CancellationToken.None).ConfigureAwait(false);
            Assert.That(m_session.ConfiguredEndpoint.Description.SecurityMode,
                Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
        }

        /// <summary>
        /// Discovery can begin before the hosted server has finished startup and accepts requests.
        /// </summary>
        private async Task<EndpointDescription?> SelectSignedEndpointAsync(string serverUrl)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            const int attempts = 30;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await CoreClientUtils.SelectEndpointAsync(
                        m_clientConfig, serverUrl, useSecurity: true, discoverTimeout: 2000,
                        m_telemetry, timeout.Token).ConfigureAwait(false);
                }
                catch (ServiceResultException ex) when (attempt < attempts &&
                    (ex.StatusCode == StatusCodes.BadNotConnected ||
                        ex.StatusCode == StatusCodes.BadRequestTimeout ||
                        ex.StatusCode == StatusCodes.BadConnectionClosed))
                {
                    await Task.Delay(250, timeout.Token).ConfigureAwait(false);
                }
            }
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_session != null)
            {
                await m_session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                await m_session.DisposeAsync().ConfigureAwait(false);
                m_session = null;
            }
            if (m_viewerSession != null)
            {
                await m_viewerSession.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                await m_viewerSession.DisposeAsync().ConfigureAwait(false);
                m_viewerSession = null;
            }
            if (m_clientConfig?.CertificateManager is IDisposable manager)
            {
                manager.Dispose();
            }
            if (m_host != null)
            {
                await m_host.StopAsync().ConfigureAwait(false);
                m_host.Dispose();
                m_host = null;
            }
            if (m_mount != null)
            {
                await m_mount.DisposeAsync().ConfigureAwait(false);
            }
            if (m_pkiRoot != null && System.IO.Directory.Exists(m_pkiRoot))
            {
                System.IO.Directory.Delete(m_pkiRoot, recursive: true);
                m_pkiRoot = null;
            }
        }

        private static async Task<bool> PollAsync(Func<bool> condition, TimeSpan timeout)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (condition())
                {
                    return true;
                }
                await Task.Delay(250).ConfigureAwait(false);
            }
            return condition();
        }

        private static async Task<T> ReadSingleAsync<T>(
            IAsyncEnumerable<T> source)
        {
            await foreach (T value in source.ConfigureAwait(false))
            {
                return value;
            }
            throw new InvalidOperationException(
                "The test streaming subscription produced no value.");
        }

        private sealed class SingleValueStreamingSubscription :
            IStreamingSubscription
        {
            private readonly DataValue m_value;

            public SingleValueStreamingSubscription(DataValue value)
            {
                m_value = value;
            }

            public IAsyncEnumerable<DataValueChange> SubscribeDataChangesAsync(
                NodeId nodeId,
                StreamingMonitoredItemOptions? options = null,
                CancellationToken ct = default)
            {
                return YieldDataChangeAsync(ct);
            }

            public IAsyncEnumerable<DataValueChange> SubscribeDataChangesAsync(
                IReadOnlyList<NodeId> nodeIds,
                StreamingMonitoredItemOptions? options = null,
                CancellationToken ct = default)
            {
                return YieldDataChangeAsync(ct);
            }

            public IAsyncEnumerable<EventNotification> SubscribeEventsAsync(
                NodeId notifierId,
                EventFilter filter,
                StreamingMonitoredItemOptions? options = null,
                CancellationToken ct = default)
            {
                return EmptyEventsAsync(ct);
            }

            public ValueTask DisposeAsync()
            {
                return default;
            }

            private async IAsyncEnumerable<DataValueChange>
                YieldDataChangeAsync(
                    [System.Runtime.CompilerServices.EnumeratorCancellation]
                    CancellationToken cancellationToken)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                yield return new DataValueChange(null, m_value, null);
            }

            private static async IAsyncEnumerable<EventNotification>
                EmptyEventsAsync(
                    [System.Runtime.CompilerServices.EnumeratorCancellation]
                    CancellationToken cancellationToken)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                yield break;
            }
        }

        private Task<List<OpenUsdConnector.RepresentationInfo>> AllRepsAsync(OpenUsdConnector connector)
        {
            return connector.DiscoverAllRepresentationsAsync(CancellationToken.None);
        }

        private async Task<ArrayOf<ReferenceDescription>> BrowseAsync(
            NodeId nodeId,
            NodeId referenceTypeId,
            uint nodeClassMask = 0,
            BrowseDirection browseDirection = BrowseDirection.Forward)
        {
            (
                ArrayOf<ArrayOf<ReferenceDescription>> results,
                ArrayOf<ServiceResult> errors
            ) = await m_session!.ManagedBrowseAsync(
                requestHeader: null,
                view: null,
                nodesToBrowse: [nodeId],
                maxResultsToReturn: 0,
                browseDirection: browseDirection,
                referenceTypeId: referenceTypeId,
                includeSubtypes: true,
                nodeClassMask: nodeClassMask,
                ct: CancellationToken.None).ConfigureAwait(false);
            for (int i = 0; i < errors.Count; i++)
            {
                Assert.That(ServiceResult.IsGood(errors[i]), Is.True);
            }
            return results[0];
        }

        private async Task<NodeId> FindChildAsync(
            NodeId parentId,
            NodeId referenceTypeId,
            string browseName)
        {
            ArrayOf<ReferenceDescription> references = await BrowseAsync(
                parentId,
                referenceTypeId).ConfigureAwait(false);
            ReferenceDescription? match = null;
            for (int i = 0; i < references.Count; i++)
            {
                if (references[i].BrowseName.Name == browseName)
                {
                    match = references[i];
                    break;
                }
            }
            Assert.That(match, Is.Not.Null, $"{browseName} was not found below {parentId}.");
            return ExpandedNodeId.ToNodeId(match!.NodeId, m_session!.NamespaceUris);
        }

        /// <summary>
        /// Resolves the representation to its owning Object through the inverse AddIn reference.
        /// </summary>
        private async Task<NodeId> FindRepresentationOwnerAsync(NodeId representationId)
        {
            ArrayOf<ReferenceDescription> owners = await BrowseAsync(
                representationId, global::Opc.Ua.ReferenceTypeIds.HasAddIn, (uint)NodeClass.Object,
                BrowseDirection.Inverse).ConfigureAwait(false);
            Assert.That(owners, Has.Count.EqualTo(1));
            return ExpandedNodeId.ToNodeId(owners[0].NodeId, m_session!.NamespaceUris);
        }

        private async Task AssertZeroFrameComponentsAsync(NodeId frameId)
        {
            NodeId positionId = await FindChildAsync(
                frameId,
                global::Opc.Ua.ReferenceTypeIds.HasComponent,
                "Position").ConfigureAwait(false);
            NodeId orientationId = await FindChildAsync(
                frameId,
                global::Opc.Ua.ReferenceTypeIds.HasComponent,
                "Orientation").ConfigureAwait(false);

            foreach (string browseName in new[] { "X", "Y", "Z" })
            {
                await AssertZeroComponentAsync(
                    positionId,
                    browseName).ConfigureAwait(false);
            }
            foreach (string browseName in new[] { "A", "B", "C" })
            {
                await AssertZeroComponentAsync(
                    orientationId,
                    browseName).ConfigureAwait(false);
            }
        }

        private async Task AssertZeroComponentAsync(
            NodeId parentId,
            string browseName)
        {
            NodeId componentId = await FindChildAsync(
                parentId,
                global::Opc.Ua.ReferenceTypeIds.HasComponent,
                browseName).ConfigureAwait(false);
            DataValue componentValue = await m_session!.ReadValueAsync(
                componentId,
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(
                    StatusCode.IsGood(componentValue.StatusCode),
                    Is.True,
                    $"{browseName} status was {componentValue.StatusCode}.");
                Assert.That(
                    componentValue.WrappedValue.TryGetValue(
                        out double numericValue),
                    Is.True,
                    $"{browseName} did not contain a Double.");
                Assert.That(numericValue, Is.Zero, $"{browseName} was not zero.");
            });
        }

        [Test]
        public async Task OpenUsdCompanionModelIsDeployedAndServedAsync()
        {
            // The running server advertises the Robotics + OpenUSD namespaces (proving
            // the runtime-imported Robotics NodeSet and the source-generated OpenUSD
            // model both loaded) and serves the OpenUSD representation type node.
            int usdNs = m_session!.NamespaceUris.GetIndex("http://opcfoundation.org/UA/OpenUSD/");
            int roboNs = m_session!.NamespaceUris.GetIndex("http://opcfoundation.org/UA/Robotics/");
            Assert.Multiple(() =>
            {
                Assert.That(usdNs, Is.GreaterThan(0), "OpenUSD namespace not advertised.");
                Assert.That(roboNs, Is.GreaterThan(0), "Robotics namespace not advertised.");
            });

            // Resolved from the generated symbolic constant (an ExpandedNodeId carrying
            // the namespace URI) rather than a numeric literal, so a model renumbering
            // can never silently invalidate this assertion.
            NodeId repType = ExpandedNodeId.ToNodeId(
                Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdRepresentationType, m_session!.NamespaceUris);
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            string bn = await connector.ReadBrowseNameAsync(repType, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(bn, Is.EqualTo("OpenUsdRepresentationType"));
        }

        [Test]
        public async Task RepresentationsAreMountedWithHasAddInAsync()
        {
            // The representation is an AddIn (§5.2), so every represented Object must
            // reference it with HasAddIn, not plain HasComponent. Both browse the same
            // way - HasAddIn is a subtype of HasComponent - so a wrong reference type
            // is invisible to every functional test and only shows up against a
            // conformance checker. Hence this assertion.
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            List<OpenUsdConnector.RepresentationInfo> reps = await AllRepsAsync(connector).ConfigureAwait(false);
            Assert.That(reps, Is.Not.Empty, "No representations discovered.");

            foreach (OpenUsdConnector.RepresentationInfo rep in reps)
            {
                ArrayOf<ReferenceDescription> owners = await BrowseAsync(
                    rep.NodeId,
                    global::Opc.Ua.ReferenceTypeIds.HasAddIn,
                    (uint)NodeClass.Object,
                    BrowseDirection.Inverse).ConfigureAwait(false);
                Assert.That(
                    owners,
                    Has.Count.EqualTo(1),
                    $"{rep.PrimPath} is not mounted on its represented Object with HasAddIn.");
            }
        }

        [Test]
        public async Task AllRepresentationsAreDiscoverableAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            List<OpenUsdConnector.RepresentationInfo> reps = await AllRepsAsync(connector).ConfigureAwait(false);

            OpenUsdConnector.RepresentationInfo? cell = reps.Find(r => r.PrimPath == CellPrim);
            OpenUsdConnector.RepresentationInfo? r1 = reps.Find(r => r.PrimPath == R1Prim);
            int axisReps = reps.FindAll(r =>
                r.PrimPath != null &&
                r.PrimPath.Contains("/Base/J", StringComparison.Ordinal) &&
                !r.PrimPath.EndsWith(ToolSuffix, StringComparison.Ordinal)).Count;

            Assert.Multiple(() =>
            {
                Assert.That(reps, Has.Count.EqualTo(17),
                    "Expected the cell, two robots, twelve axes and two grippers.");
                Assert.That(cell, Is.Not.Null, "System (RobotCell) representation not discovered.");
                Assert.That(cell!.RootLayerIdentifier, Is.EqualTo("Cell.usda"));
                Assert.That(r1, Is.Not.Null, "Robot R1 representation not discovered.");
                Assert.That(axisReps, Is.EqualTo(12), "Expected 12 axis representations (6 per robot).");
                // The system carries the RobotsAggregation (Many) component binding.
                Assert.That(cell.Components.Exists(c => c.Cardinality == OpenUsdCardinality.Many), Is.True,
                    "System representation is missing the Many RobotsAggregation.");
                // Each robot carries the AxesAggregation (Many) component binding (nested).
                Assert.That(r1!.Components.Exists(c => c.Cardinality == OpenUsdCardinality.Many), Is.True,
                    "Robot representation is missing the Many AxesAggregation (nested composition).");
            });
        }

        [Test]
        public async Task ComponentDescriptorsDeclareQualifiedMandatoryPropertiesAsync()
        {
            await using var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            List<OpenUsdConnector.RepresentationInfo> reps = await AllRepsAsync(connector).ConfigureAwait(false);
            ushort usdNs = (ushort)m_session!.NamespaceUris.GetIndex(Opc.Ua.OpenUsd.Namespaces.OpenUSD);
            var componentType = ExpandedNodeId.ToNodeId(
                Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdComponentBindingType, m_session.NamespaceUris);
            int descriptorCount = 0;
            foreach (OpenUsdConnector.RepresentationInfo rep in reps)
            {
                ArrayOf<ReferenceDescription> children = await BrowseAsync(
                    rep.NodeId, global::Opc.Ua.ReferenceTypeIds.HasComponent, (uint)NodeClass.Object)
                    .ConfigureAwait(false);
                for (int i = 0; i < children.Count; i++)
                {
                    ReferenceDescription child = children[i];
                    if (ExpandedNodeId.ToNodeId(child.TypeDefinition, m_session.NamespaceUris) != componentType)
                    {
                        continue;
                    }

                    descriptorCount++;
                    NodeId descriptorId = ExpandedNodeId.ToNodeId(child.NodeId, m_session.NamespaceUris);
                    ArrayOf<ReferenceDescription> properties = await BrowseAsync(
                        descriptorId, global::Opc.Ua.ReferenceTypeIds.HasProperty, (uint)NodeClass.Variable)
                        .ConfigureAwait(false);
                    foreach (string name in new[]
                    {
                        "BindingDefinitionId", "Enabled", "Cardinality", "CompositionArc", "TargetPrimPath",
                        "ComponentBrowsePath", "ComponentTypeDefinition"
                    })
                    {
                        int matches = 0;
                        foreach (ReferenceDescription property in properties)
                        {
                            if (property.BrowseName == new QualifiedName(name, usdNs))
                            {
                                matches++;
                            }
                        }
                        Assert.That(matches, Is.EqualTo(1),
                            $"{child.BrowseName}: {name} must be a qualified Property.");
                    }
                }
            }
            Assert.That(descriptorCount, Is.EqualTo(5), "Expected one robot, two axis and two gripper descriptors.");
        }

        [TestCase(CellPrim, "RobotsAggregation", "MotionDevices")]
        [TestCase(R1Prim, "AxesAggregation", "Axes")]
        [TestCase(R2Prim, "AxesAggregation", "Axes")]
        [TestCase(R1Prim, "GripperTool", "Gripper")]
        [TestCase(R2Prim, "GripperTool", "Gripper")]
        public async Task ComponentBrowsePathSelectsDeclaredRoboticsChildAsync(
            string primPath,
            string descriptorName,
            string childName)
        {
            ISession session = m_session!;
            await using var connector = new OpenUsdConnector(session, new MockUsdSink());
            List<OpenUsdConnector.RepresentationInfo> reps = await AllRepsAsync(connector).ConfigureAwait(false);
            OpenUsdConnector.RepresentationInfo? rep = reps.Find(candidate => candidate.PrimPath == primPath);
            Assert.That(rep, Is.Not.Null);
            NodeId owner = await FindRepresentationOwnerAsync(rep!.NodeId).ConfigureAwait(false);
            NodeId descriptorId = await FindChildAsync(rep.NodeId, global::Opc.Ua.ReferenceTypeIds.HasComponent,
                descriptorName).ConfigureAwait(false);
            NodeId selectorId = await FindChildAsync(descriptorId, global::Opc.Ua.ReferenceTypeIds.HasProperty,
                "ComponentBrowsePath").ConfigureAwait(false);
            DataValue value = await session.ReadValueAsync(selectorId, CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(value.StatusCode), Is.True);
            Assert.That(value.WrappedValue.TryGetStructure<RelativePath>(
                session.MessageContext, out RelativePath? selector), Is.True);
            Assert.That(selector!.Elements, Has.Count.EqualTo(1));
            RelativePathElement step = selector.Elements[0];
            ushort expectedNamespace = childName == "Gripper"
                ? owner.NamespaceIndex
                : (ushort)session.NamespaceUris.GetIndex(Opc.Ua.Robotics.Namespaces.Robotics);
            Assert.Multiple(() =>
            {
                Assert.That(step.TargetName, Is.EqualTo(new QualifiedName(childName, expectedNamespace)));
                Assert.That(step.ReferenceTypeId, Is.EqualTo(global::Opc.Ua.ReferenceTypeIds.HasComponent));
                Assert.That(step.IsInverse, Is.False);
            });

            TranslateBrowsePathsToNodeIdsResponse response = await session.TranslateBrowsePathsToNodeIdsAsync(
                null, [new BrowsePath { StartingNode = owner, RelativePath = selector }],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results, Has.Count.EqualTo(1));
            BrowsePathResult result = response.Results[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True);
            Assert.That(result.Targets, Has.Count.EqualTo(1));
            BrowsePathTarget target = result.Targets[0];
            Assert.That(target.RemainingPathIndex, Is.EqualTo(uint.MaxValue));
            NodeId expected = await FindChildAsync(owner, global::Opc.Ua.ReferenceTypeIds.HasComponent, childName)
                .ConfigureAwait(false);
            Assert.That(ExpandedNodeId.ToNodeId(target.TargetId, session.NamespaceUris), Is.EqualTo(expected));
        }

        [Test]
        public async Task TelemetryDescriptorsDeclareOnlyDirectSourceNodesAsync()
        {
            ISession session = m_session!;
            await using var connector = new OpenUsdConnector(session, new MockUsdSink());
            List<OpenUsdConnector.RepresentationInfo> reps = await AllRepsAsync(connector).ConfigureAwait(false);
            ushort usdNs = (ushort)session.NamespaceUris.GetIndex(Opc.Ua.OpenUsd.Namespaces.OpenUSD);
            var valueChangeType = ExpandedNodeId.ToNodeId(
                Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdValueChangeBindingType, session.NamespaceUris);
            int telemetryCount = 0;
            foreach (OpenUsdConnector.RepresentationInfo rep in reps)
            {
                ArrayOf<ReferenceDescription> children = await BrowseAsync(
                    rep.NodeId, global::Opc.Ua.ReferenceTypeIds.HasComponent, (uint)NodeClass.Object)
                    .ConfigureAwait(false);
                for (int i = 0; i < children.Count; i++)
                {
                    ReferenceDescription child = children[i];
                    if (ExpandedNodeId.ToNodeId(child.TypeDefinition, session.NamespaceUris) != valueChangeType)
                    {
                        continue;
                    }

                    telemetryCount++;
                    NodeId descriptor = ExpandedNodeId.ToNodeId(child.NodeId, session.NamespaceUris);
                    ArrayOf<ReferenceDescription> properties = await BrowseAsync(
                        descriptor, global::Opc.Ua.ReferenceTypeIds.HasProperty, (uint)NodeClass.Variable)
                        .ConfigureAwait(false);
                    NodeId sourceProperty = NodeId.Null;
                    foreach (ReferenceDescription property in properties)
                    {
                        QualifiedName name = property.BrowseName;
                        if (name == new QualifiedName("SourceNodeId", usdNs))
                        {
                            Assert.That(sourceProperty.IsNull, Is.True, $"{child.BrowseName}: duplicate source.");
                            sourceProperty = ExpandedNodeId.ToNodeId(property.NodeId, session.NamespaceUris);
                        }
                        Assert.That(name.Name, Is.Not.EqualTo("SourceBrowsePath").And.Not.EqualTo("SourceSemanticId"),
                            $"{child.BrowseName}: sample telemetry uses only a direct source.");
                    }

                    Assert.That(sourceProperty.IsNull, Is.False, $"{child.BrowseName}: missing qualified source.");
                    DataValue source = await session.ReadValueAsync(sourceProperty, CancellationToken.None)
                        .ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(StatusCode.IsGood(source.StatusCode), Is.True);
                        Assert.That(source.WrappedValue.TryGetValue(out NodeId sourceNode), Is.True);
                        Assert.That(sourceNode.IsNull, Is.False, child.BrowseName.ToString());
                    });
                }
            }
            Assert.That(telemetryCount, Is.EqualTo(32), "Expected joint, workpiece, jaw and robot pose telemetry.");
        }

        [Test]
        public async Task PositioningModelsExposeRobotLocationsAsync()
        {
            int rslNamespaceIndex = m_session!.NamespaceUris.GetIndex(
                Rsl.Namespaces.RSL);
            int gposNamespaceIndex = m_session.NamespaceUris.GetIndex(
                Gpos.Namespaces.GPOS);
            Assert.Multiple(() =>
            {
                Assert.That(rslNamespaceIndex, Is.GreaterThan(0));
                Assert.That(gposNamespaceIndex, Is.GreaterThan(0));
            });
            ArrayOf<ReferenceDescription> namespaceMetadata = await BrowseAsync(
                global::Opc.Ua.ObjectIds.Server_Namespaces,
                global::Opc.Ua.ReferenceTypeIds.HasComponent,
                (uint)NodeClass.Object).ConfigureAwait(false);
            bool hasRslMetadata = false;
            bool hasGposMetadata = false;
            for (int i = 0; i < namespaceMetadata.Count; i++)
            {
                QualifiedName browseName = namespaceMetadata[i].BrowseName;
                hasRslMetadata |=
                    browseName.NamespaceIndex == rslNamespaceIndex &&
                    browseName.Name == Rsl.Namespaces.RSL;
                hasGposMetadata |=
                    browseName.NamespaceIndex == gposNamespaceIndex &&
                    browseName.Name == Gpos.Namespaces.GPOS;
            }
            Assert.Multiple(() =>
            {
                Assert.That(hasRslMetadata, Is.True);
                Assert.That(hasGposMetadata, Is.True);
            });

            var relativeSpatialLocationsId = NodeId.Create(
                Rsl.Objects.RelativeSpatialLocations,
                Rsl.Namespaces.RSL,
                m_session!.NamespaceUris);
            var globalLocationsId = NodeId.Create(
                Gpos.Objects.GlobalLocations,
                Gpos.Namespaces.GPOS,
                m_session.NamespaceUris);

            ArrayOf<ReferenceDescription> lists = await BrowseAsync(
                relativeSpatialLocationsId,

                global::Opc.Ua.ReferenceTypeIds.Organizes,
                (uint)NodeClass.Object).ConfigureAwait(false);
            ArrayOf<ReferenceDescription> zones = await BrowseAsync(
                globalLocationsId,

                global::Opc.Ua.ReferenceTypeIds.Organizes,
                (uint)NodeClass.Object).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(lists, Has.Count.EqualTo(1));
                Assert.That(zones, Has.Count.EqualTo(1));
            });

            var listId = ExpandedNodeId.ToNodeId(
                lists[0].NodeId,
                m_session.NamespaceUris);
            var zoneId = ExpandedNodeId.ToNodeId(
                zones[0].NodeId,
                m_session.NamespaceUris);
            NodeId worldFrameId = await FindChildAsync(
                listId,

                global::Opc.Ua.ReferenceTypeIds.HasComponent,
                "WorldFrame").ConfigureAwait(false);
            await AssertZeroFrameComponentsAsync(worldFrameId)
                .ConfigureAwait(false);

            ArrayOf<ReferenceDescription> spatialObjects = await BrowseAsync(
                listId,

                global::Opc.Ua.ReferenceTypeIds.Organizes,
                (uint)NodeClass.Object).ConfigureAwait(false);
            Assert.That(spatialObjects, Has.Count.EqualTo(2));

            for (int spatialIndex = 0;
                spatialIndex < spatialObjects.Count;
                spatialIndex++)
            {
                ReferenceDescription spatialReference =
                    spatialObjects[spatialIndex];
                var spatialObjectId = ExpandedNodeId.ToNodeId(
                    spatialReference.NodeId,
                    m_session.NamespaceUris);
                NodeId positionFrameId = await FindChildAsync(
                    spatialObjectId,

                    global::Opc.Ua.ReferenceTypeIds.HasComponent,
                    "PositionFrame").ConfigureAwait(false);
                NodeId baseId = await FindChildAsync(
                    positionFrameId,

                    global::Opc.Ua.ReferenceTypeIds.HasComponent,
                    "Base").ConfigureAwait(false);
                DataValue baseValue = await m_session.ReadValueAsync(
                    baseId,
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(baseValue.WrappedValue.TryGetValue(out NodeId frameBase), Is.True);
                Assert.That(frameBase, Is.EqualTo(worldFrameId));
                NodeId frameXId = await FindChildAsync(
                    await FindChildAsync(
                        positionFrameId,
                        global::Opc.Ua.ReferenceTypeIds.HasComponent,
                        "Position").ConfigureAwait(false),
                    global::Opc.Ua.ReferenceTypeIds.HasComponent,
                    "X").ConfigureAwait(false);
                // The robot is mobile, so its frame moves continuously. Read the
                // composite frame and its X component in a single Read so the
                // server samples both from the same instant; two separate reads
                // compare two different positions and cannot agree exactly.
                var frameReads = new ReadValueId[]
                {
                    new ReadValueId
                    {
                        NodeId = positionFrameId,
                        AttributeId = Attributes.Value
                    },
                    new ReadValueId
                    {
                        NodeId = frameXId,
                        AttributeId = Attributes.Value
                    }
                };
                ReadResponse frameRead = await m_session.ReadAsync(
                    null,
                    0,
                    TimestampsToReturn.Neither,
                    frameReads,
                    CancellationToken.None).ConfigureAwait(false);
                ThreeDFrame frame = null!;
                Assert.That(
                    frameRead.Results[0].WrappedValue.TryGetValue(
                        out frame!,
                        m_session.MessageContext),
                    Is.True);
                Assert.That(
                    frameRead.Results[1].WrappedValue.TryGetValue(out double frameX),
                    Is.True);
                Assert.That(
                    frameX,
                    Is.EqualTo(frame.CartesianCoordinates.X).Within(1e-9));

                ArrayOf<ReferenceDescription> owners = await BrowseAsync(
                    spatialObjectId,

                    global::Opc.Ua.ReferenceTypeIds.HasAddIn,
                    (uint)NodeClass.Object,
                    BrowseDirection.Inverse).ConfigureAwait(false);
                Assert.That(owners, Has.Count.EqualTo(1));
                var robotId = ExpandedNodeId.ToNodeId(
                    owners[0].NodeId,
                    m_session!.NamespaceUris);
                if (owners[0].BrowseName.Name == "R1")
                {
                    NodeId attachPointsId = await FindChildAsync(
                        spatialObjectId,
                        global::Opc.Ua.ReferenceTypeIds.HasComponent,
                        "AttachPoints").ConfigureAwait(false);
                    NodeId toolFlangeId = await FindChildAsync(
                        attachPointsId,
                        global::Opc.Ua.ReferenceTypeIds.HasComponent,
                        "ToolFlange").ConfigureAwait(false);
                    await AssertZeroFrameComponentsAsync(toolFlangeId)
                        .ConfigureAwait(false);
                }
                NodeId globalLocationId = await FindChildAsync(
                    robotId,

                    global::Opc.Ua.ReferenceTypeIds.HasComponent,
                    "GlobalLocation").ConfigureAwait(false);
                NodeId positionId = await FindChildAsync(
                    globalLocationId,

                    global::Opc.Ua.ReferenceTypeIds.HasComponent,
                    "Position").ConfigureAwait(false);
                NodeId sourceId = await FindChildAsync(
                    positionId,

                    global::Opc.Ua.ReferenceTypeIds.HasProperty,
                    "SourceId").ConfigureAwait(false);
                DataValue sourceValue = await m_session.ReadValueAsync(
                    sourceId,
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(sourceValue.WrappedValue.TryGetValue(out NodeId source), Is.True);
                Assert.That(source, Is.EqualTo(zoneId));
                NodeId orientationId = await FindChildAsync(
                    globalLocationId,
                    global::Opc.Ua.ReferenceTypeIds.HasComponent,
                    "Orientation").ConfigureAwait(false);
                NodeId orientationCId = await FindChildAsync(
                    orientationId,
                    global::Opc.Ua.ReferenceTypeIds.HasComponent,
                    "C").ConfigureAwait(false);
                // Same reason as the position frame above: the orientation turns
                // as the robot drives, so the composite and its C component have
                // to be sampled by one Read to be comparable.
                var orientationReads = new ReadValueId[]
                {
                    new ReadValueId
                    {
                        NodeId = orientationId,
                        AttributeId = Attributes.Value
                    },
                    new ReadValueId
                    {
                        NodeId = orientationCId,
                        AttributeId = Attributes.Value
                    }
                };
                ReadResponse orientationRead = await m_session.ReadAsync(
                    null,
                    0,
                    TimestampsToReturn.Neither,
                    orientationReads,
                    CancellationToken.None).ConfigureAwait(false);
                ThreeDOrientation orientation = null!;
                Assert.That(
                    orientationRead.Results[0].WrappedValue.TryGetValue(
                        out orientation!,
                        m_session.MessageContext),
                    Is.True);
                Assert.That(
                    orientationRead.Results[1].WrappedValue.TryGetValue(
                        out double orientationC),
                    Is.True);
                Assert.That(
                    orientationC,
                    Is.EqualTo(orientation.C).Within(1e-9));
            }
        }

        /// <summary>
        /// A carried workpiece has to be authored where the gripper holding it is, not
        /// where the simulation has since moved it to.
        /// </summary>
        /// <remarks>
        /// The platform pose and the workpiece pose reach a connector as separate bindings.
        /// Publishing them from different loops let the part run ahead of the jaws by a
        /// quarter of a metre while the robot drove - three part widths, and plainly wrong
        /// in a viewport. The tolerance here is deliberately far looser than the defect it
        /// guards, because the two values land in the sink on separate notifications.
        /// </remarks>
        [Test]
        public async Task ACarriedPartIsAuthoredAtTheGripperItRidesInAsync()
        {
            var sink = new MockUsdSink();
            var connector = new OpenUsdConnector(m_session!, sink);
            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                bool authored = await PollAsync(
                    () => sink.WasWritten(R1Prim, "xformOp:translate") &&
                        sink.WasWritten("/Cell/Parts/Part01", "xformOp:translate"),
                    TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                Assert.That(authored, Is.True, "The cell never authored a workpiece pose.");

                double worst = 0.0;
                var deviations = new List<double>();
                for (int attempt = 0; attempt < 240; attempt++)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    foreach (string robotPrim in new[] { R1Prim, R2Prim })
                    {
                        // Only judge a stowed arm. The joint angles and the workpiece pose
                        // land in the sink on separate notifications, and during a fast arm
                        // sweep a few milliseconds of straddle between them is metres of
                        // tool travel - an artefact of sampling, not of the server. Stowed
                        // is also exactly when the platform is driving, which is when the
                        // defect this guards showed.
                        if (!TryReadPose(sink, robotPrim, out RigidTransform tcp, out bool stowed) ||
                            !stowed)
                        {
                            continue;
                        }
                        (double tx, double ty, double tz) = tcp.Origin;
                        foreach (string partPrim in s_partPrims)
                        {
                            if (!TryReadVector(sink, partPrim, "xformOp:translate",
                                out double px, out double py, out double pz))
                            {
                                continue;
                            }
                            // A resting part sits on a table at 0.7875 m, or on the floor
                            // after a dropped grip. Only a carried one rides up at the tool
                            // centre point, so the height is what says it is being held -
                            // proximity alone would match a block on a table the robot
                            // happens to be parked beside.
                            if (pz < 0.95)
                            {
                                continue;
                            }
                            double distance = Math.Sqrt(
                                ((px - tx) * (px - tx)) +
                                ((py - ty) * (py - ty)) +
                                ((pz - tz) * (pz - tz)));
                            // Attribute the part to the robot holding it; the other robot
                            // may be carrying one of its own on the far side of the cell.
                            if (distance > 0.5)
                            {
                                continue;
                            }
                            deviations.Add(distance);
                            worst = Math.Max(worst, distance);
                        }
                    }
                }

                Assert.That(deviations, Is.Not.Empty,
                    "No workpiece was ever authored near a tool centre point.");

                // The median, not the worst case. The platform pose and the workpiece pose
                // are separate bindings arriving on separate notifications, so a sample read
                // between the two lands up to one publish period apart - 50 ms at 0.85 m/s
                // is 43 mm - however coherent the server was. That straddle is occasional
                // and symmetric, so the median stays well inside it. A server publishing the
                // two from loops at different rates is wrong in *every* sample while the
                // robot drives, and was wrong by 0.25 m to 0.49 m, which is what this
                // catches with an order of magnitude to spare.
                deviations.Sort();
                double median = deviations[deviations.Count / 2];
                Assert.That(median, Is.LessThan(0.05),
                    $"A carried workpiece sat {median:F3} m from its gripper (worst {worst:F3} m).");

                // A high percentile rather than the absolute worst case. The
                // straddle above is bounded by how long the sampler was starved
                // between the two notifications, which a loaded CI agent can
                // stretch well past a publish period - a single unlucky sample
                // reached 0.213 m and failed a 0.20 m worst-case bound on an
                // otherwise healthy run. The defect this guards is systematic:
                // it puts *every* sample 0.25 m to 0.49 m out while the robot
                // drives, so it fails the 95th percentile just as surely, while
                // one starved sample no longer can.
                double p95 = deviations[Math.Min(
                    deviations.Count - 1,
                    (int)Math.Ceiling(deviations.Count * 0.95) - 1)];
                Assert.That(p95, Is.LessThan(0.20),
                    $"A carried workpiece sat {p95:F3} m from its gripper at the 95th " +
                    $"percentile of {deviations.Count} samples (worst {worst:F3} m).");
            }
            finally
            {
                await connector.DisposeAsync().ConfigureAwait(false);
            }
        }

        private static readonly string[] s_partPrims =
        [
            "/Cell/Parts/Part01",
            "/Cell/Parts/Part02",
            "/Cell/Parts/Part03"
        ];

        /// <summary>
        /// Rebuilds a robot's tool centre point from the values authored into the scene.
        /// </summary>
        private static bool TryReadPose(
            MockUsdSink sink,
            string robotPrim,
            out RigidTransform tcp,
            out bool stowed)
        {
            tcp = RigidTransform.Identity;
            stowed = false;
            if (!TryReadVector(sink, robotPrim, "xformOp:translate",
                    out double x, out double y, out double _) ||
                !TryReadVector(sink, robotPrim, "xformOp:rotateXYZ",
                    out double _, out double _, out double heading))
            {
                return false;
            }

            var axes = new double[RobotKinematics.AxisCount];
            for (int i = 0; i < s_axisPrims.Length; i++)
            {
                if (!sink.TryGetWritten(
                        robotPrim + "/" + s_axisPrims[i].Path,
                        s_axisPrims[i].Op,
                        out Variant value) ||
                    !value.TryGetValue(out double angle))
                {
                    return false;
                }
                axes[i] = angle;
            }

            stowed = true;
            ArrayOf<double> transport = RobotAgent.TransportPose;
            for (int i = 0; i < axes.Length; i++)
            {
                if (Math.Abs(axes[i] - transport[i]) > 1e-6)
                {
                    stowed = false;
                    break;
                }
            }

            tcp = RobotKinematics.ComputeToolCentrePoint(
                RobotKinematics.CreateMountPose(x, y, 0.0, heading), axes);
            return true;
        }

        private static readonly (string Path, string Op)[] s_axisPrims =
        [
            ("Base/J1", "xformOp:rotateZ"),
            ("Base/J1/J2", "xformOp:rotateY"),
            ("Base/J1/J2/J3", "xformOp:rotateY"),
            ("Base/J1/J2/J3/J4", "xformOp:rotateX"),
            ("Base/J1/J2/J3/J4/J5", "xformOp:rotateY"),
            ("Base/J1/J2/J3/J4/J5/J6", "xformOp:rotateX")
        ];

        private static bool TryReadVector(
            MockUsdSink sink,
            string primPath,
            string propertyName,
            out double x,
            out double y,
            out double z)
        {
            x = 0.0;
            y = 0.0;
            z = 0.0;
            if (!sink.TryGetWritten(primPath, propertyName, out Variant value) ||
                !value.TryGetValue(out ArrayOf<double> vector) ||
                vector.Count != 3)
            {
                return false;
            }
            x = vector[0];
            y = vector[1];
            z = vector[2];
            return true;
        }

        [Test]
        public async Task RobotPositionsDriveLiveOpenUsdSceneAsync()
        {
            var sink = new MockUsdSink();
            var connector = new OpenUsdConnector(m_session!, sink);
            List<OpenUsdConnector.RepresentationInfo> representations =
                await AllRepsAsync(connector).ConfigureAwait(false);
            OpenUsdConnector.RepresentationInfo? r1 = representations.Find(
                representation => representation.PrimPath == R1Prim);
            OpenUsdConnector.RepresentationInfo? r2 = representations.Find(
                representation => representation.PrimPath == R2Prim);
            Assert.That(r1, Is.Not.Null);
            Assert.That(r2, Is.Not.Null);
            var r1Properties = new HashSet<string>(StringComparer.Ordinal);
            var r2Properties = new HashSet<string>(StringComparer.Ordinal);
            foreach (OpenUsdConnector.BindingInfo binding in r1!.Bindings)
            {
                if (binding.PropertyName != null)
                {
                    r1Properties.Add(binding.PropertyName);
                }
            }
            foreach (OpenUsdConnector.BindingInfo binding in r2!.Bindings)
            {
                if (binding.PropertyName != null)
                {
                    r2Properties.Add(binding.PropertyName);
                }
            }
            string[] expectedProperties =
            [
                "xformOp:translate",
                "xformOp:rotateXYZ",
                "inputs:latitude",
                "inputs:longitude",
                "inputs:elevation"
            ];
            Assert.Multiple(() =>
            {
                Assert.That(
                    r1Properties,
                    Is.SupersetOf(expectedProperties),
                    $"R1 bindings: {string.Join(", ", r1Properties)}");
                Assert.That(
                    r2Properties,
                    Is.SupersetOf(expectedProperties),
                    $"R2 bindings: {string.Join(", ", r2Properties)}");
            });
            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                bool authored = await PollAsync(
                    () => sink.WasWritten(R1Prim, "xformOp:translate") &&
                        sink.WasWritten(R2Prim, "xformOp:translate") &&
                        sink.WasWritten(R1Prim, "xformOp:rotateXYZ") &&
                        sink.WasWritten(R2Prim, "xformOp:rotateXYZ") &&
                        sink.WasWritten(R1Prim, "inputs:latitude") &&
                        sink.WasWritten(R1Prim, "inputs:longitude") &&
                        sink.WasWritten(R1Prim, "inputs:elevation") &&
                        sink.WasWritten(R2Prim, "inputs:latitude") &&
                        sink.WasWritten(R2Prim, "inputs:longitude") &&
                        sink.WasWritten(R2Prim, "inputs:elevation"),
                    TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                Assert.That(authored, Is.True);

                Assert.That(
                    sink.TryGetWritten(R1Prim, "xformOp:translate", out Variant firstR1),
                    Is.True);
                Assert.That(
                    sink.TryGetWritten(R2Prim, "xformOp:translate", out Variant firstR2),
                    Is.True);
                Assert.That(firstR1.TryGetValue(out ArrayOf<double> firstR1Vector), Is.True);
                Assert.That(firstR2.TryGetValue(out ArrayOf<double> firstR2Vector), Is.True);

                // The robots now follow a coordinated duty cycle rather than a continuous
                // sine path, so either of them can legitimately be standing still at any
                // instant - gripping, dwelling at a station or charging. Poll until each has
                // been seen to move instead of assuming it moves within a fixed window; the
                // point of the assertion is that live positions reach the scene.
                double r1Moved = 0.0;
                double r2Moved = 0.0;
                ArrayOf<double> secondR1Vector = firstR1Vector;
                ArrayOf<double> secondR2Vector = firstR2Vector;
                for (int attempt = 0; attempt < 90 && (r1Moved <= 0.001 || r2Moved <= 0.001);
                    attempt++)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    if (sink.TryGetWritten(R1Prim, "xformOp:translate", out Variant sampleR1) &&
                        sampleR1.TryGetValue(out ArrayOf<double> sampleR1Vector))
                    {
                        secondR1Vector = sampleR1Vector;
                        r1Moved = Math.Max(
                            r1Moved,
                            Math.Abs(sampleR1Vector[0] - firstR1Vector[0]) +
                            Math.Abs(sampleR1Vector[1] - firstR1Vector[1]));
                    }
                    if (sink.TryGetWritten(R2Prim, "xformOp:translate", out Variant sampleR2) &&
                        sampleR2.TryGetValue(out ArrayOf<double> sampleR2Vector))
                    {
                        secondR2Vector = sampleR2Vector;
                        r2Moved = Math.Max(
                            r2Moved,
                            Math.Abs(sampleR2Vector[0] - firstR2Vector[0]) +
                            Math.Abs(sampleR2Vector[1] - firstR2Vector[1]));
                    }
                }
                Assert.Multiple(() =>
                {
                    Assert.That(r1Moved, Is.GreaterThan(0.001));
                    Assert.That(r2Moved, Is.GreaterThan(0.001));

                    // Separation in the plane, not along X. The robots pass each other in
                    // opposite corridor lanes, so there are instants where their X is all
                    // but identical and the 1.5 m between them is entirely in Y. Asserted
                    // once both have been seen to move, because until the first sample
                    // arrives each platform sits on the zero frame and the pair coincides.
                    double dx = secondR1Vector[0] - secondR2Vector[0];
                    double dy = secondR1Vector[1] - secondR2Vector[1];
                    Assert.That(
                        Math.Sqrt((dx * dx) + (dy * dy)),
                        Is.GreaterThan(0.5));
                });
            }
            finally
            {
                await connector.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task PositioningClientsConsumeRobotLocationsAsync()
        {
            var rslClient = new RelativeSpatialLocationClient(
                m_session!,
                m_telemetry);
            var lists = new List<PositioningObjectEntry>();
            await foreach (PositioningObjectEntry entry in
                rslClient.EnumerateSpatialObjectListsAsync(
                    CancellationToken.None).ConfigureAwait(false))
            {
                lists.Add(entry);
            }
            Assert.That(lists, Has.Count.EqualTo(1));

            var spatialObjects = new List<PositioningObjectEntry>();
            await foreach (PositioningObjectEntry entry in
                rslClient.EnumerateSpatialObjectsAsync(
                    lists[0].NodeId,
                    CancellationToken.None).ConfigureAwait(false))
            {
                spatialObjects.Add(entry);
            }
            Assert.That(spatialObjects, Has.Count.EqualTo(2));
            RelativeSpatialFrameValue frame = await rslClient
                .ReadPositionFrameAsync(
                    spatialObjects[0].NodeId,
                    CancellationToken.None).ConfigureAwait(false);
            ResolvedRelativeSpatialFrame resolvedFrame = await rslClient
                .ResolveFrameToWorldAsync(
                    frame.NodeId,
                    AngleUnit.Degrees,
                    CancellationToken.None).ConfigureAwait(false);
            // The robot drives continuously, so the frame read above and the
            // server-side resolve are two samples of a moving value and can never
            // match exactly. Bracket the resolve with a second read: the world
            // transform must equal the frame's own translation at some instant
            // between them, which is exactly the invariant under test - a chain
            // that wrongly contributed an offset would fall outside the bracket.
            RelativeSpatialFrameValue frameAfter = await rslClient
                .ReadPositionFrameAsync(
                    spatialObjects[0].NodeId,
                    CancellationToken.None).ConfigureAwait(false);
            double frameXLower = Math.Min(
                frame.Frame.CartesianCoordinates.X,
                frameAfter.Frame.CartesianCoordinates.X);
            double frameXUpper = Math.Max(
                frame.Frame.CartesianCoordinates.X,
                frameAfter.Frame.CartesianCoordinates.X);
            Assert.Multiple(() =>
            {
                Assert.That(frame.BaseNodeId.IsNull, Is.False);
                Assert.That(frame.Frame.CartesianCoordinates, Is.Not.Null);
                Assert.That(frame.Frame.Orientation, Is.Not.Null);
                Assert.That(StatusCode.IsGood(frame.StatusCode), Is.True);
                Assert.That(resolvedFrame.FrameChain.Count, Is.EqualTo(2));
            });

            var gposClient = new GlobalPositioningClient(
                m_session!,
                m_telemetry);
            var zones = new List<PositioningObjectEntry>();
            await foreach (PositioningObjectEntry entry in
                gposClient.EnumerateZonesAsync(
                    CancellationToken.None).ConfigureAwait(false))
            {
                zones.Add(entry);
            }
            Assert.That(zones, Has.Count.EqualTo(1));

            ArrayOf<ReferenceDescription> owners = await BrowseAsync(
                spatialObjects[0].NodeId,

                global::Opc.Ua.ReferenceTypeIds.HasAddIn,
                (uint)NodeClass.Object,
                BrowseDirection.Inverse).ConfigureAwait(false);
            var robotId = ExpandedNodeId.ToNodeId(
                owners[0].NodeId,
                m_session!.NamespaceUris);
            NodeId globalLocationId = await FindChildAsync(
                robotId,

                global::Opc.Ua.ReferenceTypeIds.HasComponent,
                "GlobalLocation").ConfigureAwait(false);
            NodeId globalPositionId = await FindChildAsync(
                globalLocationId,

                global::Opc.Ua.ReferenceTypeIds.HasComponent,
                "Position").ConfigureAwait(false);
            Positioning.Client.GlobalLocationValue location =
                await gposClient
                .ReadGlobalLocationAsync(
                    globalLocationId,
                    CancellationToken.None).ConfigureAwait(false);
            Positioning.Client.GlobalPositionValue position =
                await gposClient
                .ReadGlobalPositionAsync(
                    globalPositionId,
                    CancellationToken.None).ConfigureAwait(false);
            ThreeDCartesianCoordinates localPosition = await gposClient
                .GlobalToLocalAsync(
                    zones[0].NodeId,
                    location.Location.Position,
                    AngleUnit.Degrees,
                    cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
            S3DGeographicCoordinateDataType roundTrip = await gposClient
                .LocalToGlobalAsync(
                    zones[0].NodeId,
                    localPosition,
                    AngleUnit.Degrees,
                    cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
            RelativeSpatialFrameValue observedFrame = await ReadSingleAsync(
                rslClient.ObserveFrameAsync(
                    frame.NodeId,
                    new SingleValueStreamingSubscription(
                        new DataValue(
                            Variant.From(new ExtensionObject(frame.Frame)),
                            StatusCodes.Good))))
                .ConfigureAwait(false);
            Positioning.Client.GlobalLocationValue observedLocation =
                await ReadSingleAsync(
                    gposClient.ObserveGlobalLocationAsync(
                        globalLocationId,
                        new SingleValueStreamingSubscription(
                            new DataValue(
                                Variant.From(new ExtensionObject(location.Location)),
                                StatusCodes.Good))))
                .ConfigureAwait(false);
            PositioningNodeVersionChange nodeVersion = await ReadSingleAsync(
                rslClient.ObserveNodeVersionAsync(
                    lists[0].NodeId,
                    new SingleValueStreamingSubscription(
                        new DataValue(Variant.From("3"), StatusCodes.Good))))
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(location.Location.Position.Longitude, Is.Not.Zero);
                Assert.That(location.Location.Position.Latitude, Is.Not.Zero);
                Assert.That(location.SourceNodeId, Is.EqualTo(zones[0].NodeId));
                Assert.That(location.CoordinateReferenceSystem, Is.EqualTo(4326));
                Assert.That(position.SourceNodeId, Is.EqualTo(zones[0].NodeId));
                Assert.That(position.CoordinateReferenceSystem, Is.EqualTo(4326));
                Assert.That(
                    resolvedFrame.TransformToWorld.Translation.X,
                    Is.InRange(frameXLower - 1e-9, frameXUpper + 1e-9));
                Assert.That(
                    roundTrip.Longitude,
                    Is.EqualTo(location.Location.Position.Longitude).Within(1e-8));
                Assert.That(observedFrame.NodeId, Is.EqualTo(frame.NodeId));
                Assert.That(
                    observedLocation.NodeId,
                    Is.EqualTo(globalLocationId));
                Assert.That(nodeVersion.NodeVersion, Is.EqualTo("3"));
                Assert.That(StatusCode.IsGood(location.StatusCode), Is.True);
            });
        }

        [Test]
        public async Task AxisPositionsArticulateJointsAsync()
        {
            var sink = new MockUsdSink();
            await using var connector = new OpenUsdConnector(m_session!, sink);
            List<OpenUsdConnector.RepresentationInfo> reps = await AllRepsAsync(connector).ConfigureAwait(false);
            List<OpenUsdConnector.RepresentationInfo> axes = reps.FindAll(rep =>
                rep.PrimPath is { } path && path.Contains("/Base/J", StringComparison.Ordinal) &&
                !path.EndsWith(ToolSuffix, StringComparison.Ordinal));
            Assert.That(axes, Has.Count.EqualTo(12));
            var targets = new List<(string Path, string Property)>();
            foreach (OpenUsdConnector.RepresentationInfo axis in axes)
            {
                Assert.That(axis.Bindings, Has.Count.EqualTo(1), $"{axis.PrimPath} must have one joint binding.");
                OpenUsdConnector.BindingInfo binding = axis.Bindings[0];
                NodeId owner = await FindRepresentationOwnerAsync(axis.NodeId).ConfigureAwait(false);
                NodeId parameterSet = await FindChildAsync(owner,
                    global::Opc.Ua.ReferenceTypeIds.HasComponent, "ParameterSet").ConfigureAwait(false);
                NodeId actualPosition = await FindChildAsync(parameterSet,
                    global::Opc.Ua.ReferenceTypeIds.HasComponent, "ActualPosition").ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(binding.SourceNodeId, Is.EqualTo(actualPosition), axis.PrimPath);
                    Assert.That(binding.SourceSemanticId, Is.Null.Or.Empty);
                    Assert.That(binding.SourceBrowsePath, Is.Null);
                    Assert.That(binding.PrimPath, Is.EqualTo(axis.PrimPath));
                    Assert.That(binding.PropertyName, Does.StartWith("xformOp:rotate"));
                });
                targets.Add((binding.PrimPath!, binding.PropertyName!));
            }
            Assert.Multiple(() =>
            {
                Assert.That(targets, Does.Contain((R1Prim + "/Base/J1", "xformOp:rotateZ")));
                Assert.That(targets, Does.Contain((R1Prim + "/Base/J1/J2/J3", "xformOp:rotateY")));
                Assert.That(targets, Does.Contain((R2Prim + "/Base/J1", "xformOp:rotateZ")));
            });
            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(await PollAsync(
                () => targets.TrueForAll(target => sink.WasWritten(target.Path, target.Property)),
                TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.True, "Not all twelve joints were authored.");
            var initial = new List<(string Path, string Property, double Value)>();
            foreach ((string path, string property) in targets)
            {
                Assert.That(sink.TryGetWritten(path, property, out Variant first), Is.True);
                Assert.That(first.TryGetValue(out double rotation), Is.True, $"{path}.{property} is not a double.");
                initial.Add((path, property, rotation));
            }

            // Either robot may be travelling with its arm stowed when the connector starts.
            Assert.That(await PollAsync(
                () => initial.Exists(sample => sink.TryGetWritten(sample.Path, sample.Property, out Variant next) &&
                    next.TryGetValue(out double updated) && Math.Abs(updated - sample.Value) > 0.01),
                TimeSpan.FromSeconds(35)).ConfigureAwait(false), Is.True,
                "No joint position changed as the simulation ran.");
        }

        [Test]
        public async Task RobotsAggregateAsReferencePrimsAsync()
        {
            string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), System.IO.Path.GetRandomFileName());
            string layer = System.IO.Path.Combine(directory, "live.usda");
            var sink = new MockUsdSink();
            await using var connector = new OpenUsdConnector(
                m_session!, new CompositeUsdSink(sink, new UsdFileSink(layer)));
            try
            {
                List<OpenUsdConnector.FetchedAsset> assets = await connector
                    .FetchServedAssetsAsync(directory, CancellationToken.None).ConfigureAwait(false);
                Assert.That(assets.Exists(asset => asset.Identifier == "robot.usda" && asset.DigestVerified), Is.True);
                Assert.That(assets.Exists(asset => asset.Identifier == "tool.usda" && asset.DigestVerified), Is.True);

                await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
                await connector.StopAsync().ConfigureAwait(false);
                string authored = System.IO.File.ReadAllText(layer);
                Assert.Multiple(() =>
                {
                    Assert.That(sink.IsPrimActive(R1Prim), Is.True, "R1 prim not active.");
                    Assert.That(sink.IsPrimActive(R2Prim), Is.True, "R2 prim not active.");
                    Assert.That(authored.Split(["@robot.usda@</Robot>"], StringSplitOptions.None),
                        Has.Length.EqualTo(3));
                    Assert.That(authored.Split(["@tool.usda@</Gripper>"], StringSplitOptions.None),
                        Has.Length.EqualTo(3));
                    Assert.That(authored, Does.Not.Contain("instanceable = true"));
                });
            }
            finally
            {
                await connector.StopAsync().ConfigureAwait(false);
                if (System.IO.Directory.Exists(directory))
                {
                    System.IO.Directory.Delete(directory, recursive: true);
                }
            }
        }

        [Test]
        public async Task AxesComposeAsNestedChildMarkersAsync()
        {
            // Nested composition (§5.12): each robot is composed of its 6 axes (Many,
            // Child) — the connector composes an axis component prim per axis under the
            // robot scope.
            var sink = new MockUsdSink();
            var connector = new OpenUsdConnector(m_session!, sink);
            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                Assert.Multiple(() =>
                {
                    foreach (string robot in new[] { R1Prim, R2Prim })
                    {
                        for (int axis = 1; axis <= 6; axis++)
                        {
                            string path = robot + "/A" + axis.ToString(CultureInfo.InvariantCulture);
                            Assert.That(sink.IsPrimActive(path), Is.True, $"{path} was not composed.");
                        }
                    }
                });
            }
            finally
            {
                await connector.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task EmergencyStopDrivesSafetyVisualsAsync()
        {
            var sink = new MockUsdSink();
            var connector = new OpenUsdConnector(m_session!, sink);
            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
            // The emergency-stop pulses periodically; wait long enough to observe at
            // least one visibility authoring on the beacon and a robot warning halo.
            bool authored = await PollAsync(
                () => sink.WasWritten("/Cell/SafetyBeacon", "visibility") &&
                    sink.WasWritten("/Cell/Robots/R1/Warning", "visibility"),
                TimeSpan.FromSeconds(35)).ConfigureAwait(false);
            await connector.StopAsync().ConfigureAwait(false);

            Assert.That(authored, Is.True,
                "Emergency-stop alarm bindings did not author the safety beacon + robot warning visibility.");
        }

        [Test]
        public async Task StaticGrippersComposeAtTheirFlangesAsync()
        {
            var sink = new MockUsdSink();
            await using var connector = new OpenUsdConnector(m_session!, sink);
            List<OpenUsdConnector.RepresentationInfo> reps = await AllRepsAsync(connector).ConfigureAwait(false);
            foreach (string robot in new[] { R1Prim, R2Prim })
            {
                OpenUsdConnector.RepresentationInfo? rep = reps.Find(r => r.PrimPath == robot);
                Assert.That(rep, Is.Not.Null);
                OpenUsdConnector.ComponentInfo? tool =
                    rep!.Components.Find(c => c.TargetPrimPath == robot + ToolSuffix);
                Assert.That(tool, Is.Not.Null);
                Assert.Multiple(() =>
                {
                    Assert.That(tool!.Enabled, Is.True);
                    Assert.That(tool.Dynamic, Is.False);
                    Assert.That(tool.Cardinality, Is.EqualTo(OpenUsdCardinality.One));
                    Assert.That(tool.Arc, Is.EqualTo(OpenUsdCompositionArc.Reference));
                    Assert.That(tool.ComponentAssetReference, Is.EqualTo("@tool.usda@</Gripper>"));
                });
            }
            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(sink.IsPrimActive(R1Prim + ToolSuffix), Is.True);
                Assert.That(sink.IsPrimActive(R2Prim + ToolSuffix), Is.True);
            });
        }

        [Test]
        public async Task SpeedOverrideCommandIsFailClosedByDefault()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            // Opt-in: with commands disabled (the default), actuation is refused.
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await connector.IssueCommandAsync(50.0, CancellationToken.None).ConfigureAwait(false));
        }

        [Test]
        public async Task SpeedOverrideDeclarationTargetsReadOnlyVariableForViewerAsync()
        {
            ISession session = m_viewerSession!;
            await using var connector = new OpenUsdConnector(session, new MockUsdSink());
            List<OpenUsdConnector.RepresentationInfo> reps = await AllRepsAsync(connector).ConfigureAwait(false);
            OpenUsdConnector.RepresentationInfo? cell = reps.Find(rep => rep.PrimPath == CellPrim);
            Assert.That(cell, Is.Not.Null);
            List<OpenUsdConnector.BindingInfo> commands =
                cell!.Bindings.FindAll(binding => binding.Intent == OpenUsdIntentProfile.UsdToUaCommand);
            Assert.That(commands, Has.Count.EqualTo(1));
            OpenUsdConnector.BindingInfo command = commands[0];
            OpenUsdConnector.RepresentationInfo? robot = reps.Find(rep => rep.PrimPath == R1Prim);
            Assert.That(robot, Is.Not.Null);
            NodeId parameters = await FindChildAsync(await FindRepresentationOwnerAsync(robot!.NodeId)
                .ConfigureAwait(false), global::Opc.Ua.ReferenceTypeIds.HasComponent, "ParameterSet")
                .ConfigureAwait(false);
            NodeId target = await FindChildAsync(parameters,
                global::Opc.Ua.ReferenceTypeIds.HasComponent, "SpeedOverride").ConfigureAwait(false);
            ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = target, AttributeId = Attributes.UserAccessLevel }],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results, Has.Count.EqualTo(1));
            DataValue access = response.Results[0];
            Assert.Multiple(() =>
            {
                Assert.That(command.CommandTargetNodeId, Is.EqualTo(target));
                Assert.That(command.SignalRole, Is.EqualTo(OpenUsdSignalRole.Controllable));
                Assert.That(command.SourceNodeId.IsNull, Is.True);
                Assert.That(command.SourceBrowsePath, Is.Null);
                Assert.That(command.SourceSemanticId, Is.Null.Or.Empty);
                Assert.That(command.PropertyName, Is.EqualTo("inputs:speedOverride"));
                Assert.That(command.CommandTriggerPropertyName, Is.EqualTo(command.PropertyName));
                Assert.That(StatusCode.IsGood(access.StatusCode), Is.True);
                Assert.That(access.WrappedValue.TryGetValue(out byte permissions), Is.True);
                Assert.That(permissions & AccessLevels.CurrentWrite, Is.Zero);
            });
        }

        [Test]
        public async Task StageRootLayerDigestVerifiesAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            List<OpenUsdConnector.RepresentationInfo> reps = await AllRepsAsync(connector).ConfigureAwait(false);
            OpenUsdConnector.RepresentationInfo? cell = reps.Find(r => r.PrimPath == CellPrim);
            Assert.That(cell, Is.Not.Null);

            // §5.2: the digest covers the *resolved root-layer content*, not the
            // identifier string, and a connector shall refuse a layer whose digest
            // does not match.
            Assert.That(cell!.DigestAlgorithm, Is.EqualTo(OpenUsdDigestAlgorithm.Sha256));
            Assert.That(cell!.RootLayerDigest.IsNull, Is.False);
            Assert.That(cell!.RootLayerDigest.Length, Is.EqualTo(32));
            bool verified = await connector
                .VerifyStageDigestAsync(cell!, CancellationToken.None).ConfigureAwait(false);
            Assert.That(verified, Is.True, "RootLayerDigest failed verification.");

            byte[] corrupted = System.Text.Encoding.UTF8.GetBytes("#usda 1.0\n(tampered)\n");
            Assert.That(OpenUsdConnector.VerifyStageDigest(cell!, corrupted), Is.False,
                "Connector accepted a root layer whose content does not match the digest.");
        }

        [Test]
        public async Task ServedAssetsAreFetchedVerifiedAndCachedAsync()
        {
            // §5.15 asset content delivery: the server serves its USD layer closure
            // (Cell.usda RootLayer + robot.usda + tool.usda) via Part 5 FileType; the
            // connector streams, verifies each digest, and caches them locally.
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            string cacheDir = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "RobotAssetCache", System.IO.Path.GetRandomFileName());
            try
            {
                List<OpenUsdConnector.FetchedAsset> assets =
                    await connector.FetchServedAssetsAsync(cacheDir, CancellationToken.None).ConfigureAwait(false);

                OpenUsdConnector.FetchedAsset? root = assets.Find(a => a.Kind == OpenUsdAssetKind.RootLayer);
                Assert.Multiple(() =>
                {
                    Assert.That(assets, Has.Count.EqualTo(3), "Expected 3 served layers.");
                    Assert.That(assets.Exists(a => a.Identifier == "Cell.usda" &&
                        a.Kind == OpenUsdAssetKind.RootLayer), Is.True, "Cell.usda RootLayer not served.");
                    Assert.That(assets.Exists(a => a.Identifier == "robot.usda"), Is.True, "robot.usda not served.");
                    Assert.That(assets.Exists(a => a.Identifier == "tool.usda"), Is.True, "tool.usda not served.");
                    Assert.That(assets.TrueForAll(a => a.DigestVerified), Is.True,
                        "A served layer failed digest verification.");
                    Assert.That(assets.TrueForAll(a =>
                        System.IO.File.Exists(a.LocalPath) && new System.IO.FileInfo(a.LocalPath).Length > 0),
                        Is.True, "A served layer was not cached to disk.");
                    Assert.That(root, Is.Not.Null, "No RootLayer served.");
                    Assert.That(System.IO.File.ReadAllText(root!.LocalPath).TrimStart(),
                        Does.StartWith("#usda"), "Cached root layer is not valid USD text.");
                });
            }
            finally
            {
                if (System.IO.Directory.Exists(cacheDir))
                {
                    System.IO.Directory.Delete(cacheDir, recursive: true);
                }
            }
        }
    }
}
