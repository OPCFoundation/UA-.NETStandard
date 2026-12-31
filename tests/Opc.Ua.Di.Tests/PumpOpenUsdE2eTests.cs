// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.OpenUsd.Client;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.XRegistry.Server;
using Pumps;

namespace Opc.Ua.Di.Tests
{
    /// <summary>
    /// End-to-end validation of the draft OPC UA — OpenUSD Bindings companion
    /// specification against the PumpDeviceIntegrationServer. Starts the pump
    /// server via the generic host, connects a real client session, discovers the
    /// OpenUsdRepresentation AddIn + live bindings on Pump #1, subscribes to the
    /// bound source Variables, and drives an <see cref="OpenUsdConnector"/> that
    /// converts values and writes them into a <see cref="MockUsdSink"/> — the
    /// CI-friendly stand-in for a USD/Omniverse sink.
    /// </summary>
    [TestFixture]
    [Category("Pumps")]
    [Category("OpenUsd")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class PumpOpenUsdE2eTests
    {
        private ITelemetryContext m_telemetry = null!;
        private IHost? m_host;

        /// <summary>
        /// Pumps the fixture's server materialises, which is the
        /// PumpDeviceIntegrationOptions default.
        /// </summary>
        private const int ExpectedPumpCount = 2;
        private const string PumpScope = "/Plant/Pumps/";
        private const string FirstPumpPrim = PumpScope + "Pump_5F1";

        private ISession? m_session;
        private ISession? m_authenticatedSession;
        private ApplicationConfiguration m_clientConfig = null!;

        /// <summary>
        /// Supplies a test identity so command refusal is exercised after successful authentication.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812",
            Justification = "Instantiated by the server's dependency injection via AddIdentityAuthenticator.")]
        internal sealed class TestUserAuthenticator : Opc.Ua.Identity.IUserTokenAuthenticator
        {
            internal const string UserName = "pump-test-user";
            internal static readonly string Password = Guid.NewGuid().ToString("N");

            public UserTokenType TokenType => UserTokenType.UserName;

            public string? IssuedTokenProfileUri => null;

            public ValueTask<Opc.Ua.Identity.AuthenticationResult> AuthenticateAsync(
                Opc.Ua.Identity.AuthenticationContext context,
                CancellationToken ct = default)
            {
                if (context.TokenHandler is not UserNameIdentityTokenHandler handler)
                {
                    return new ValueTask<Opc.Ua.Identity.AuthenticationResult>(
                        Opc.Ua.Identity.AuthenticationResult.NotHandled);
                }
                byte[]? password = handler.DecryptedPassword;
                if (handler.UserName != UserName ||
                    password == null ||
                    System.Text.Encoding.UTF8.GetString(password) != Password)
                {
                    return new ValueTask<Opc.Ua.Identity.AuthenticationResult>(
                        Opc.Ua.Identity.AuthenticationResult.Reject(
                            new ServiceResult(StatusCodes.BadUserAccessDenied)));
                }
                return new ValueTask<Opc.Ua.Identity.AuthenticationResult>(
                    Opc.Ua.Identity.AuthenticationResult.Accept(new UserIdentity(handler)));
            }
        }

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
            string serverUrl = $"opc.tcp://localhost:{port}/PumpDeviceIntegrationServer";
            string pkiRoot = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "PumpOpenUsdE2e", System.IO.Path.GetRandomFileName());

            HostApplicationBuilder hostBuilder = Host.CreateApplicationBuilder();
            hostBuilder.Logging.ClearProviders();
            hostBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
            hostBuilder.Services
                .AddOpcUa()
                .AddServer(o =>
                {
                    o.ApplicationName = "PumpOpenUsdE2eServer";
                    o.ApplicationUri = "urn:localhost:OPCFoundation:PumpOpenUsdE2eServer";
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
                .AddPumpOpenUsd()
                .AddIdentityAuthenticator<TestUserAuthenticator>()
                .AddNodeManager<global::Pumps.PumpNodeManagerFactory>();
            m_host = hostBuilder.Build();
            await m_host.StartAsync().ConfigureAwait(false);

            m_clientConfig = new ApplicationConfiguration(m_telemetry)
            {
                ApplicationName = "PumpOpenUsdE2eClient",
                ApplicationUri = "urn:localhost:OPCFoundation:PumpOpenUsdE2eClient",
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = System.IO.Path.Combine(pkiRoot, "own"),
                        SubjectName = "CN=PumpOpenUsdE2eClient, O=OPC Foundation"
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

            var appInstance = new Opc.Ua.Configuration.ApplicationInstance(m_clientConfig, m_telemetry);
            await appInstance.CheckApplicationInstanceCertificatesAsync(true).ConfigureAwait(false);

            m_clientConfig.CertificateManager ??= CertificateManagerFactory.Create(
                m_clientConfig.SecurityConfiguration, m_telemetry);
            m_clientConfig.CertificateManager.AcceptError = static (cert, err) => true;

            // The hosted endpoint opens asynchronously after the host starts.
            EndpointDescription? endpointDescription = null;
            for (int attempt = 0; attempt < 40; attempt++)
            {
                try
                {
                    endpointDescription = await CoreClientUtils.SelectEndpointAsync(
                        m_clientConfig, serverUrl, useSecurity: true, m_telemetry, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (endpointDescription != null)
                    {
                        break;
                    }
                }
                catch (Exception)
                {
                    // not ready yet
                }
                await Task.Delay(500).ConfigureAwait(false);
            }
            Assert.That(endpointDescription, Is.Not.Null, "Server endpoint did not become available.");
            Assert.That(endpointDescription!.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));

            var endpoint = new ConfiguredEndpoint(
                null, endpointDescription!, EndpointConfiguration.Create(m_clientConfig));
            var sessionFactory = new DefaultSessionFactory(m_telemetry);
            m_session = await sessionFactory.CreateAsync(
                m_clientConfig, endpoint, updateBeforeConnect: false,
                sessionName: "PumpOpenUsdE2e", sessionTimeout: 60000,
                identity: new UserIdentity(new AnonymousIdentityToken()),
                preferredLocales: default, ct: CancellationToken.None).ConfigureAwait(false);
            m_authenticatedSession = await sessionFactory.CreateAsync(
                m_clientConfig, endpoint, updateBeforeConnect: false,
                sessionName: "PumpOpenUsdE2eAuthenticated", sessionTimeout: 60000,
                identity: new UserIdentity(
                    TestUserAuthenticator.UserName,
                    System.Text.Encoding.UTF8.GetBytes(TestUserAuthenticator.Password)),
                preferredLocales: default, ct: CancellationToken.None).ConfigureAwait(false);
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
            if (m_authenticatedSession != null)
            {
                await m_authenticatedSession.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                await m_authenticatedSession.DisposeAsync().ConfigureAwait(false);
                m_authenticatedSession = null;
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
        }

        /// <summary>
        /// The normal sample registration must not authorize an unrelated stage or replacement layer.
        /// </summary>
        [Test]
        public async Task SampleProviderRejectsOtherScopesAndChangedContentAsync()
        {
            IOpenUsdHostedStageProvider provider = m_host!.Services.GetRequiredService<IOpenUsdHostedStageProvider>();
            Assert.That(provider.FindMount("robots"), Is.Null);
            OpenUsdHostedStageMount mount = provider.FindMount("pumps")!;
            Assert.That(mount.Stage.ClosureId!.Value, Is.Not.Empty);
            XRegistryLocalGroupResult group = await mount.Owner.AdmitLocalGroupAsync(mount.Group).ConfigureAwait(false);
            var replacement = new XRegistry.Server.XRegistryLocalPayloadRequest(
                group.Selection!.ResourceCollections[0], "Plant.usda", "model/vnd.usda", ByteString.From("changed"u8))
            {
                DomainKind = (int)OpenUsd.OpenUsdAssetKindEnum.RootLayer
            };
            var result = await mount.Owner.AdmitLocalPayloadAsync(replacement).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            Assert.That(result.Selection, Is.Null);
        }

        [Test]
        public void OpenUsdCompanionModelIsDeployedAndServed()
        {
            // The running server advertises the OpenUSD namespace ...
            int ns = m_session!.NamespaceUris.GetIndex("http://opcfoundation.org/UA/OpenUSD/");
            Assert.That(ns, Is.GreaterThan(0), "OpenUSD namespace not advertised by the server.");

            // ... and serves the companion type nodes (proves the NodeSet loaded).
            // Resolved from the generated symbolic constant (an ExpandedNodeId carrying
            // the namespace URI) rather than a numeric literal, so a model renumbering
            // can never silently invalidate this assertion.
            NodeId repType = ExpandedNodeId.ToNodeId(
                Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdRepresentationType, m_session!.NamespaceUris);
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            string bn = connector.ReadBrowseNameAsync(repType, CancellationToken.None)
                .GetAwaiter().GetResult();
            Assert.That(bn, Is.EqualTo("OpenUsdRepresentationType"));
        }

        [Test]
        public async Task OpenUsdFacilityIsBrowsableFromServerObjectAsync()
        {
            // F1 regression: the well-known OpenUSD facility must be a browsable
            // component of the Server Object (i=2253), so a spec-conformant connector
            // can Browse Server -> OpenUSD -> Representations without hard-coding NodeIds.
            var browseServer = new BrowseDescription
            {
                NodeId = Opc.Ua.ObjectIds.Server,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = Opc.Ua.ReferenceTypeIds.HasComponent,
                IncludeSubtypes = false,
                NodeClassMask = 0,
                ResultMask = (uint)BrowseResultMask.All
            };
            BrowseResponse serverChildren = await m_session!.BrowseAsync(
                null!, null!, 0, new BrowseDescription[] { browseServer }, CancellationToken.None)
                .ConfigureAwait(false);

            int ns = m_session.NamespaceUris.GetIndex(Opc.Ua.OpenUsd.Namespaces.OpenUSD);
            Assert.That(ns, Is.GreaterThan(0));
            Assert.That(StatusCode.IsGood(serverChildren.Results[0].StatusCode), Is.True);
            ReferenceDescription openUsd = serverChildren.Results[0].References.ToList().Single(
                reference => reference.BrowseName == new QualifiedName("OpenUSD", (ushort)ns));
            Assert.That(ExpandedNodeId.ToNodeId(openUsd.TypeDefinition, m_session.NamespaceUris),
                Is.EqualTo(ExpandedNodeId.ToNodeId(
                    Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdRootType, m_session.NamespaceUris)));

            // ... and Representations is reachable one hop below it.
            var openUsdId = ExpandedNodeId.ToNodeId(openUsd.NodeId, m_session.NamespaceUris);
            var browseRoot = new BrowseDescription
            {
                NodeId = openUsdId,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = Opc.Ua.ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                NodeClassMask = 0,
                ResultMask = (uint)BrowseResultMask.All
            };
            BrowseResponse rootChildren = await m_session!.BrowseAsync(
                null!, null!, 0, new BrowseDescription[] { browseRoot }, CancellationToken.None)
                .ConfigureAwait(false);
            bool hasRepresentations = false;
            ArrayOf<ReferenceDescription> rootRefs = rootChildren.Results[0].References;
            for (int i = 0; i < rootRefs.Count; i++)
            {
                if (rootRefs[i].BrowseName == new QualifiedName("Representations", (ushort)ns))
                {
                    hasRepresentations = true;
                    break;
                }
            }
            Assert.That(hasRepresentations, Is.True,
                "Representations registry is not reachable from Server/OpenUSD.");

            ReferenceDescription stages = rootRefs.ToList().Single(
                reference => reference.BrowseName == new QualifiedName("Stages", (ushort)ns));
            var browseStages = new BrowseDescription
            {
                NodeId = ExpandedNodeId.ToNodeId(stages.NodeId, m_session.NamespaceUris),
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = Opc.Ua.ReferenceTypeIds.Organizes,
                IncludeSubtypes = true,
                NodeClassMask = (uint)NodeClass.Object,
                ResultMask = (uint)BrowseResultMask.All
            };
            BrowseResponse stageChildren = await m_session.BrowseAsync(
                null!, null!, 0, new BrowseDescription[] { browseStages }, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(stageChildren.Results[0].StatusCode), Is.True);
            Assert.That(stageChildren.Results[0].References, Has.Count.EqualTo(1),
                "PlantStage is not reachable through Server/OpenUSD/Stages/Organizes.");
            var connector = new OpenUsdConnector(m_session, new MockUsdSink());
            OpenUsdConnector.RepresentationInfo? representation = await PumpRepAsync(connector).ConfigureAwait(false);
            Assert.That(representation, Is.Not.Null);
            NodeId stageId = ExpandedNodeId.ToNodeId(
                stageChildren.Results[0].References[0].NodeId, m_session.NamespaceUris);
            Assert.That(stageId, Is.EqualTo(representation!.StageNodeId),
                "The registered stage must match the representation's Stage value.");

            ReferenceDescription artifacts = rootRefs.ToList().Single(
                reference => reference.BrowseName == new QualifiedName("Artifacts", (ushort)ns));
            Assert.That(
                ExpandedNodeId.ToNodeId(artifacts.TypeDefinition, m_session.NamespaceUris),
                Is.EqualTo(ExpandedNodeId.ToNodeId(
                    Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdArtifactRegistryType, m_session.NamespaceUris)));
            ArrayOf<ReferenceDescription> collections = await BrowseObjectsAsync(
                ExpandedNodeId.ToNodeId(artifacts.NodeId, m_session.NamespaceUris),
                Opc.Ua.ReferenceTypeIds.Organizes).ConfigureAwait(false);
            Assert.That(collections.ToList().Select(reference => reference.BrowseName),
                Is.EquivalentTo(new QualifiedName[]
                {
                    new("usdassetgroups", (ushort)ns),
                    new("usdschemaplugingroups", (ushort)ns)
                }));
            ReferenceDescription assetGroups = collections.ToList().Single(
                reference => reference.BrowseName == new QualifiedName("usdassetgroups", (ushort)ns));
            ArrayOf<ReferenceDescription> groups = await BrowseObjectsAsync(
                ExpandedNodeId.ToNodeId(assetGroups.NodeId, m_session.NamespaceUris),
                Opc.Ua.ReferenceTypeIds.Organizes).ConfigureAwait(false);
            Assert.That(groups, Has.Count.EqualTo(1));
            Assert.That(groups[0].BrowseName.Name, Is.EqualTo("pumps"));
            Assert.That(ExpandedNodeId.ToNodeId(groups[0].TypeDefinition, m_session.NamespaceUris),
                Is.EqualTo(ExpandedNodeId.ToNodeId(
                    Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdAssetGroupType, m_session.NamespaceUris)));
            var groupId = ExpandedNodeId.ToNodeId(groups[0].NodeId, m_session.NamespaceUris);
            ArrayOf<ReferenceDescription> assetCollections = await BrowseObjectsAsync(
                groupId, Opc.Ua.ReferenceTypeIds.Organizes).ConfigureAwait(false);
            Assert.That(assetCollections, Has.Count.EqualTo(1));
            Assert.That(assetCollections[0].BrowseName, Is.EqualTo(new QualifiedName("usdassets", (ushort)ns)));
            ArrayOf<ReferenceDescription> resources = await BrowseObjectsAsync(
                ExpandedNodeId.ToNodeId(assetCollections[0].NodeId, m_session.NamespaceUris),
                Opc.Ua.ReferenceTypeIds.Organizes).ConfigureAwait(false);
            Assert.That(resources, Has.Count.EqualTo(2));

            ArrayOf<ReferenceDescription> stageObjects = await BrowseObjectsAsync(
                stageId, Opc.Ua.ReferenceTypeIds.HasComponent).ConfigureAwait(false);
            ReferenceDescription view = stageObjects.ToList().Single(
                reference => reference.BrowseName.Name == "Assets");
            ArrayOf<ReferenceDescription> viewResources = await BrowseObjectsAsync(
                ExpandedNodeId.ToNodeId(view.NodeId, m_session.NamespaceUris),
                Opc.Ua.ReferenceTypeIds.Organizes).ConfigureAwait(false);
            Assert.That(viewResources.ToList().Select(reference => reference.NodeId),
                Is.EquivalentTo(resources.ToList().Select(reference => reference.NodeId)),
                "Stage Assets must reference the same logical resources as the artifact registry.");

            foreach (ReferenceDescription resource in resources.ToList())
            {
                ArrayOf<ReferenceDescription> components = await BrowseObjectsAsync(
                    ExpandedNodeId.ToNodeId(resource.NodeId, m_session.NamespaceUris),
                    Opc.Ua.ReferenceTypeIds.HasComponent).ConfigureAwait(false);
                ReferenceDescription versions = components.ToList().Single(
                    reference => reference.BrowseName.Name == "Versions");
                ArrayOf<ReferenceDescription> exact = await BrowseObjectsAsync(
                    ExpandedNodeId.ToNodeId(versions.NodeId, m_session.NamespaceUris),
                    Opc.Ua.ReferenceTypeIds.Organizes).ConfigureAwait(false);
                Assert.That(exact, Has.Count.EqualTo(1));
                Assert.That(exact[0].NodeId, Is.Not.EqualTo(resource.NodeId));
                Assert.That(exact[0].BrowseName.Name, Is.EqualTo("1"));
            }

            async Task<ArrayOf<ReferenceDescription>> BrowseObjectsAsync(NodeId nodeId, NodeId referenceType)
            {
                BrowseResponse response = await m_session!.BrowseAsync(
                    null!, null!, 0,
                    new BrowseDescription[]
                    {
                        new()
                        {
                            NodeId = nodeId,
                            BrowseDirection = BrowseDirection.Forward,
                            ReferenceTypeId = referenceType,
                            IncludeSubtypes = false,
                            NodeClassMask = (uint)NodeClass.Object,
                            ResultMask = (uint)BrowseResultMask.All
                        }
                    },
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True);
                return response.Results[0].References;
            }
        }

        [Test]
        public async Task RepresentationAndBindingsAreDiscoverableAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            OpenUsdConnector.RepresentationInfo? rep = await PumpRepAsync(connector).ConfigureAwait(false);

            Assert.That(rep, Is.Not.Null, "OpenUsdRepresentation not discovered on Pump_1.");
            Assert.That(rep!.PrimPath, Is.EqualTo(FirstPumpPrim));
            Assert.That(rep.StageNodeId.IsNull, Is.False);
            Assert.That(rep.RootLayerIdentifier, Is.EqualTo("Plant.usda"));
            // Layout (1) + telemetry (10) + supervision alarms (3) + command (1).
            Assert.That(rep.Bindings, Has.Count.EqualTo(15));
        }

        [Test]
        public async Task RepresentationsAreMountedWithHasAddInAsync()
        {
            // The representation is an AddIn (§5.2), so every represented Object must
            // reference it with HasAddIn, not plain HasComponent. Both browse the same
            // way - HasAddIn is a subtype of HasComponent - so a wrong reference type
            // is invisible to every functional test and only shows up against a
            // conformance checker. Hence this assertion.
            //
            // Every representation is checked, not just the pump's: an earlier version
            // of this test looked at Pump #1 alone and would have waved through the
            // plant-aggregation representation that arrived later on a separate branch
            // still carrying HasComponent.
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            System.Collections.Generic.List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None)
                    .ConfigureAwait(false);
            Assert.That(reps, Is.Not.Empty, "No representations discovered.");

            foreach (OpenUsdConnector.RepresentationInfo rep in reps)
            {
                _ = await BrowseRepresentationOwnerAsync(rep).ConfigureAwait(false);
            }
        }

        private async Task<ReferenceDescription> BrowseRepresentationOwnerAsync(OpenUsdConnector.RepresentationInfo rep)
        {
            ArrayOf<ReferenceDescription> owners = await BrowseObjectsAsync(
                rep.NodeId, Opc.Ua.ReferenceTypeIds.HasAddIn, BrowseDirection.Inverse).ConfigureAwait(false);
            Assert.That(owners, Has.Count.EqualTo(1),
                $"{rep.PrimPath} is not mounted on exactly one represented Object with HasAddIn.");
            return owners[0];
        }

        private async Task<ArrayOf<ReferenceDescription>> BrowseObjectsAsync(
            NodeId start, NodeId referenceType, BrowseDirection direction)
        {
            var browse = new BrowseDescription
            {
                NodeId = start,
                BrowseDirection = direction,
                ReferenceTypeId = referenceType,
                IncludeSubtypes = false,
                NodeClassMask = (uint)NodeClass.Object,
                ResultMask = (uint)BrowseResultMask.All
            };
            BrowseResponse response = await m_session!.BrowseAsync(
                null, null, 0, [browse], CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True, start.ToString());
            return response.Results[0].References;
        }

        [Test]
        public async Task MassFlowReadoutAndControllableCommandAreDiscoverableAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            OpenUsdConnector.RepresentationInfo? rep = await PumpRepAsync(connector).ConfigureAwait(false);
            Assert.That(rep, Is.Not.Null);

            OpenUsdConnector.BindingInfo massFlow = rep!.Bindings.Single(b => b.PropertyName == "inputs:massFlow");
            OpenUsdConnector.BindingInfo command = rep.Bindings.Single(
                b => b.Intent == OpenUsdIntentProfile.UsdToUaCommand);
            Assert.That(massFlow.SourceNodeId.IsNull, Is.False, "MassFlow must resolve to a UA Variable.");
            string source = await connector.ReadBrowseNameAsync(massFlow.SourceNodeId, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(source, Is.EqualTo("MassFlow"));
                Assert.That(massFlow.SourceSemanticId, Is.Null.Or.Empty);
                Assert.That(massFlow.SignalRole, Is.EqualTo(OpenUsdSignalRole.Observable));
                Assert.That(command.SignalRole, Is.EqualTo(OpenUsdSignalRole.Controllable));
                Assert.That(command.CommandTargetNodeId.IsNull, Is.False);
            });
        }

        [Test]
        public async Task StageRootLayerDigestVerifiesAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            OpenUsdConnector.RepresentationInfo? rep = await PumpRepAsync(connector).ConfigureAwait(false);
            Assert.That(rep, Is.Not.Null);

            // §5.2: the digest is computed over the resolved root-layer *content*, not
            // over the identifier string, and a connector shall refuse to open a layer
            // whose digest does not match.
            Assert.That(rep!.DigestAlgorithm, Is.EqualTo(OpenUsdDigestAlgorithm.Sha256));
            Assert.That(rep!.RootLayerDigest.IsNull, Is.False);
            Assert.That(rep!.RootLayerDigest.Length, Is.EqualTo(32));
            bool verified = await connector
                .VerifyStageDigestAsync(rep!, CancellationToken.None).ConfigureAwait(false);
            Assert.That(verified, Is.True, "RootLayerDigest failed verification.");
        }

        [Test]
        public async Task StageRootLayerDigestRefusesCorruptedContentAsync()
        {
            // §5.2 negative: a connector shall refuse to open a layer whose digest does
            // not match the resolved content. Flipping a single byte of the served root
            // layer must be detected — which is only possible because the digest covers
            // the content and not the (unchanged) identifier string.
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            OpenUsdConnector.RepresentationInfo? rep = await PumpRepAsync(connector).ConfigureAwait(false);
            Assert.That(rep, Is.Not.Null);

            byte[] corrupted = System.Text.Encoding.UTF8.GetBytes("#usda 1.0\n(tampered)\n");
            Assert.That(OpenUsdConnector.VerifyStageDigest(rep!, corrupted), Is.False,
                "Connector accepted a root layer whose content does not match the digest.");
        }

        [Test]
        public async Task AlarmBindingDrivesUsdVisibilityAsync()
        {
            var sink = new MockUsdSink();
            var connector = new OpenUsdConnector(m_session!, sink);
            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.Delay(2000, CancellationToken.None).ConfigureAwait(false);
            await connector.StopAsync().ConfigureAwait(false);

            // The UaAlarmToUsd binding subscribes the alarm-active aspect and authors
            // the alarm-ring visibility token (initially "invisible" until an alarm).
            Assert.That(sink.WasWritten(FirstPumpPrim + "/AlarmRing", "visibility"), Is.True,
                "Alarm binding did not author AlarmRing visibility.");
        }

        [Test]
        public async Task CommandBindingIsFailClosedByDefault()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            // Opt-in: with commands disabled (the default), actuation is refused.
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await connector.IssueCommandAsync(10.0, CancellationToken.None).ConfigureAwait(false));
        }

        [Test]
        public async Task CommandOptInWithoutAuthorityLeavesAuthenticatedSetpointsUnchangedAsync()
        {
            Assert.That(m_authenticatedSession!.Identity.TokenType, Is.EqualTo(UserTokenType.UserName));
            await AssertCommandRefusedWithoutAuthorityAsync(m_authenticatedSession).ConfigureAwait(false);
        }

        [Test]
        public async Task CommandIsRefusedForUnauthorizedSessionAsync()
        {
            Assert.That(m_session!.Identity.TokenType, Is.EqualTo(UserTokenType.Anonymous));
            await AssertCommandRefusedWithoutAuthorityAsync(m_session).ConfigureAwait(false);
        }

        private static async Task AssertCommandRefusedWithoutAuthorityAsync(ISession session)
        {
            var connector = new OpenUsdConnector(session, new MockUsdSink(), enableCommands: true);
            System.Collections.Generic.List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None).ConfigureAwait(false);
            NodeId[] targets = reps.SelectMany(r => r.Bindings)
                .Where(b => b.Enabled &&
                    b.Intent == OpenUsdIntentProfile.UsdToUaCommand &&
                    b.SignalRole == OpenUsdSignalRole.Controllable)
                .Select(b => b.CommandTargetNodeId)
                .ToArray();
            Assert.That(targets, Has.Length.EqualTo(ExpectedPumpCount));
            Assert.That(targets, Is.Unique);
            Assert.That(targets.All(target => !target.IsNull), Is.True);

            double[] before = await ReadSetpointsAsync().ConfigureAwait(false);
            bool issued = await connector.IssueCommandAsync(before.Max() + 7.0, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(issued, Is.False, "Connector opt-in must not grant command authority.");
            Assert.That(await ReadSetpointsAsync().ConfigureAwait(false), Is.EqualTo(before),
                "A refused command must not change any pump's setpoint.");

            async Task<double[]> ReadSetpointsAsync()
            {
                var reads = targets.SelectMany(target => new[]
                {
                    new ReadValueId { NodeId = target, AttributeId = Attributes.Value },
                    new ReadValueId { NodeId = target, AttributeId = Attributes.UserAccessLevel }
                }).ToArray();
                ReadResponse response = await session.ReadAsync(
                    null, 0, TimestampsToReturn.Neither, reads, CancellationToken.None).ConfigureAwait(false);
                var values = new double[targets.Length];
                for (int i = 0; i < targets.Length; i++)
                {
                    DataValue value = response.Results[i * 2];
                    DataValue access = response.Results[(i * 2) + 1];
                    Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, targets[i].ToString());
                    Assert.That(value.WrappedValue.TryGetValue(out values[i]), Is.True, targets[i].ToString());
                    Assert.That(StatusCode.IsGood(access.StatusCode), Is.True, targets[i].ToString());
                    Assert.That(access.WrappedValue.TryGetValue(out byte userAccess), Is.True, targets[i].ToString());
                    Assert.That(userAccess & AccessLevels.CurrentWrite, Is.Zero,
                        "The server must withhold setpoint write access even after authentication.");
                }
                return values;
            }
        }

        [Test]
        public async Task HistoryReplayDegradesGracefullyOnNonHistorizingSourceAsync()
        {
            // The demo pump does not historize, so history replay finds no
            // UaHistoryToUsd binding and returns 0 without throwing. This validates
            // the connector's Part 11 code path and documents the requirement that a
            // history binding needs a historizing source (spec finding).
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            int authored = await connector.ReplayHistoryAsync(
                DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(authored, Is.Zero);
        }

        [Test]
        public async Task LiveValuesFlowThroughConnectorToUsdSinkAsync()
        {
            var sink = new MockUsdSink();
            var connector = new OpenUsdConnector(m_session!, sink);

            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);

            try
            {
                (string PrimPath, string Property)[] expected = Enumerable.Range(1, ExpectedPumpCount)
                    .SelectMany(i => new[]
                    {
                        ($"{PumpScope}Pump_5F{i}/Impeller", "xformOp:rotateZ"),
                        ($"{PumpScope}Pump_5F{i}/Body", "primvars:displayColor"),
                        ($"{PumpScope}Pump_5F{i}/Discharge/Gauge/Needle", "xformOp:rotateZ"),
                        ($"{PumpScope}Pump_5F{i}/Motor/Nameplate", "inputs:massFlow")
                    }).ToArray();
                await PollAsync(() => expected.All(p => sink.WasWritten(p.PrimPath, p.Property)),
                    TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    foreach ((string primPath, string property) in expected)
                    {
                        Assert.That(sink.WasWritten(primPath, property), Is.True, $"{primPath}.{property}");
                    }
                });
            }
            finally
            {
                await connector.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task PumpComponentsComposeChildPrimsAsync()
        {
            // 1:1 composition (§5.12): the pump is composed of an Impeller and a Bearing,
            // each mapped to a child prim (arc=Child).
            var sink = new MockUsdSink();
            var connector = new OpenUsdConnector(m_session!, sink);
            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                Assert.Multiple(() =>
                {
                    Assert.That(sink.WasPrimComposed(FirstPumpPrim + "/Impeller"), Is.True,
                        "Impeller component prim not composed.");
                    Assert.That(sink.WasPrimComposed(FirstPumpPrim + "/Bearing"), Is.True,
                        "Bearing component prim not composed.");
                });
            }
            finally
            {
                await connector.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task OnlySimulatedPumpsAreComposedAsync()
        {
            // The rendered hall holds exactly the pumps the connected server
            // simulates. The ProductionLine aggregation and the cross-server
            // component are address-space topology, not machines anyone drives,
            // so composing them put pumps in the twin that no client could
            // account for - and a federated pump from another server is not this
            // server's to show at all.
            var sink = new MockUsdSink();
            var connector = new OpenUsdConnector(m_session!, sink);
            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                Assert.Multiple(() =>
                {
                    for (int i = 1; i <= ExpectedPumpCount; i++)
                    {
                        string prim = $"{PumpScope}Pump_5F{i}";
                        Assert.That(sink.WasPrimComposed(prim), Is.True, prim);
                        Assert.That(sink.IsPrimActive(prim), Is.True, prim);
                    }
                    Assert.That(sink.WasPrimComposed($"{PumpScope}Pump_5F{ExpectedPumpCount + 1}"),
                        Is.False, "A pump the server does not simulate was composed.");
                    Assert.That(sink.WasPrimComposed(PumpScope + "Pump_1"), Is.False,
                        "A raw BrowseName must not also become a USD prim name.");
                    Assert.That(sink.WasPrimComposed("/Plant/Line1/Pumps/P_201"), Is.False,
                        "An aggregated line pump was composed into the twin.");
                    Assert.That(sink.WasPrimComposed("/Plant/Line1/RemotePump"), Is.False,
                        "The cross-server pump was composed into the twin.");
                    Assert.That(sink.ComposedPrimCount, Is.EqualTo(ExpectedPumpCount * 3),
                        "Only pump roots and their two component prims should be composed.");
                });
            }
            finally
            {
                await connector.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ComponentBindingsAreDiscoverableAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            System.Collections.Generic.List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None).ConfigureAwait(false);

            OpenUsdConnector.RepresentationInfo? pump = reps.Find(r => r.PrimPath == FirstPumpPrim);
            OpenUsdConnector.RepresentationInfo? plant = reps.Find(r => r.PrimPath == "/Plant");

            NodeId pumpType = ExpandedNodeId.ToNodeId(Opc.Ua.Pumps.ObjectTypeIds.PumpType, m_session!.NamespaceUris);
            Assert.Multiple(() =>
            {
                Assert.That(reps, Has.Count.GreaterThanOrEqualTo(2), "Expected plant + pump representations.");
                Assert.That(pump, Is.Not.Null);
                Assert.That(pump!.Components, Has.Count.EqualTo(2), "Pump should have 2 (1:1) component bindings.");
                Assert.That(plant, Is.Not.Null, "The plant aggregation representation was not discovered.");
                Assert.That(plant!.Components, Has.Count.EqualTo(1));
                OpenUsdConnector.ComponentInfo composition = plant.Components.Single();
                Assert.That(composition.Cardinality, Is.EqualTo(OpenUsdCardinality.Many));
                Assert.That(composition.Arc, Is.EqualTo(OpenUsdCompositionArc.Reference));
                Assert.That(composition.ComponentAssetReference, Is.EqualTo("@pump.usda@</Pump>"));
                Assert.That(composition.ComponentTypeDefinition, Is.EqualTo(pumpType));
            });

            ReferenceDescription owner = await BrowseRepresentationOwnerAsync(plant!).ConfigureAwait(false);
            var ownerId = ExpandedNodeId.ToNodeId(owner.NodeId, m_session!.NamespaceUris);
            ArrayOf<ReferenceDescription> members = await BrowseObjectsAsync(
                ownerId, Opc.Ua.ReferenceTypeIds.HasComponent, BrowseDirection.Forward).ConfigureAwait(false);
            Assert.That(members.ToList()
                .Where(member => ExpandedNodeId.ToNodeId(member.TypeDefinition, m_session.NamespaceUris) == pumpType)
                .Select(member => member.BrowseName.Name),
                Is.EquivalentTo(Enumerable.Range(1, ExpectedPumpCount).Select(i => $"Pump_{i}")),
                "The plant must aggregate the configured pumps without relying on DI navigation.");
        }

        /// <summary>
        /// Every configured pump has to be a twin in its own right: its own prim,
        /// discoverable through the registry, and driven by its own simulation.
        /// The sample previously bound every pump to one hard-coded prim path and
        /// registered only the first representation, so a server started with
        /// <c>--pumps N</c> rendered a single machine.
        /// </summary>
        [Test]
        public async Task EveryConfiguredPumpIsAnIndependentTwinAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            System.Collections.Generic.List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None)
                    .ConfigureAwait(false);

            System.Collections.Generic.List<OpenUsdConnector.RepresentationInfo> pumps = reps.FindAll(
                r => r.PrimPath != null &&
                    r.PrimPath.StartsWith(PumpScope, StringComparison.Ordinal) &&
                    r.PrimPath.AsSpan(PumpScope.Length).IndexOf('/') < 0);

            Assert.Multiple(() =>
            {
                Assert.That(pumps.Select(r => r.PrimPath),
                    Is.EquivalentTo(Enumerable.Range(1, ExpectedPumpCount).Select(i => $"{PumpScope}Pump_5F{i}")),
                    "Every configured pump must publish a discoverable representation.");
                foreach (OpenUsdConnector.RepresentationInfo pump in pumps)
                {
                    string primPath = pump.PrimPath!;
                    Assert.That(pump.Bindings, Is.Not.Empty, primPath);
                    Assert.That(
                        pump.Bindings.TrueForAll(b =>
                            b.PrimPath == primPath ||
                            b.PrimPath?.StartsWith(primPath + "/", StringComparison.Ordinal) == true),
                        Is.True,
                        primPath + " has a binding that targets another pump's prim.");
                }
            });

            // The shaft angle is integrated per pump from its own phase-shifted
            // duty point, so two pumps can never report the same angle.
            var pumpNodes = new System.Collections.Generic.HashSet<ExpandedNodeId>();
            var shaftNodes = new System.Collections.Generic.HashSet<NodeId>();
            var angles = new System.Collections.Generic.List<double>();
            foreach (OpenUsdConnector.RepresentationInfo pump in pumps)
            {
                ReferenceDescription owner = await BrowseRepresentationOwnerAsync(pump).ConfigureAwait(false);
                Assert.That(pumpNodes.Add(owner.NodeId), Is.True, "Two representations share a pump Object.");
                Assert.That(pump.PrimPath, Is.EqualTo(PumpScope +
                    owner.BrowseName.Name!.Replace("_", "_5F", StringComparison.Ordinal)));
                OpenUsdConnector.BindingInfo shaft = pump.Bindings.Single(
                    b => b.Intent == OpenUsdIntentProfile.UaToUsdTelemetry &&
                        b.PropertyName == "xformOp:rotateZ" &&
                        b.PrimPath == pump.PrimPath + "/Impeller");
                Assert.That(shaft.SourceNodeId.IsNull, Is.False, pump.PrimPath + " did not resolve its shaft source.");
                Assert.That(shaft.SourceSemanticId, Is.Null.Or.Empty);
                Assert.That(shaftNodes.Add(shaft.SourceNodeId), Is.True, "Two pumps share the same shaft Variable.");
                DataValue value = await m_session!.ReadValueAsync(
                    shaft.SourceNodeId, CancellationToken.None).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, pump.PrimPath);
                Assert.That(value.WrappedValue.TryGetValue(out double angle), Is.True);
                angles.Add(angle);
            }

            Assert.That(angles.Distinct().Count(), Is.EqualTo(angles.Count),
                "Every pump must integrate its own shaft angle.");
        }

        /// <summary>
        /// Asserts that every prim a transform binding targets declares the op the
        /// connector actually authors in its <c>xformOpOrder</c>.
        /// A Translation, Rotation or Scale render target resolves to a single
        /// <c>xformOp:transform</c> matrix; every other <c>xformOp:</c> property is
        /// authored under its own name. USD only evaluates ops named in
        /// <c>xformOpOrder</c>, and the list is uniform, so a connector cannot add
        /// itself to it from a stronger layer. When the asset named the wrong op the
        /// value was silently discarded, which parked every composed pump on the
        /// origin - the hall rendered N stacked machines and looked like it held one.
        /// </summary>
        [Test]
        public async Task TransformBindingsTargetDeclaredXformOpsAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            string cacheDir = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "PumpXformOps", System.IO.Path.GetRandomFileName());
            try
            {
                System.Collections.Generic.List<OpenUsdConnector.FetchedAsset> assets =
                    await connector.FetchServedAssetsAsync(cacheDir, CancellationToken.None).ConfigureAwait(false);
                OpenUsdConnector.FetchedAsset? component = assets.Find(a => a.Identifier == "pump.usda");
                Assert.That(component, Is.Not.Null, "pump.usda was not served.");
                string layer = System.IO.File.ReadAllText(component!.LocalPath);

                OpenUsdConnector.RepresentationInfo? pump = await PumpRepAsync(connector).ConfigureAwait(false);
                Assert.That(pump, Is.Not.Null);

                System.Collections.Generic.List<OpenUsdConnector.BindingInfo> transforms =
                    pump!.Bindings.FindAll(b => b.PropertyName != null &&
                        b.PropertyName.StartsWith("xformOp:", StringComparison.Ordinal));
                Assert.That(transforms, Is.Not.Empty, "The pump publishes no transform bindings.");

                Assert.Multiple(() =>
                {
                    foreach (OpenUsdConnector.BindingInfo binding in transforms)
                    {
                        // Bindings address the composed stage (/Plant/Pumps/Pump_5F1/...);
                        // the asset authors the same prims under its own root (/Pump/...).
                        string assetPath = "/Pump" + binding.PrimPath![pump.PrimPath!.Length..];
                        string authored = AuthoredOpFor(binding.PropertyName!);
                        Assert.That(
                            DeclaredXformOps(layer, assetPath),
                            Does.Contain(authored),
                            $"{assetPath} is bound to {binding.PropertyName}, which a connector authors as " +
                            $"{authored}, but it does not list {authored} in xformOpOrder - so USD discards " +
                            "every value written to it.");
                    }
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

        /// <summary>
        /// Returns the xform op a connector authors for a bound op name. Translation,
        /// rotation and scale are accumulated into one matrix so that the op order
        /// never has to be rewritten from a stronger layer; anything else, such as the
        /// scalar <c>xformOp:rotateZ</c> a shaft uses, is authored under its own name.
        /// </summary>
        private static string AuthoredOpFor(string propertyName)
        {
            return propertyName is "xformOp:translate" or "xformOp:rotateXYZ" or "xformOp:scale"
                ? "xformOp:transform"
                : propertyName;
        }

        /// <summary>
        /// Reads the <c>xformOpOrder</c> declared on a prim in a USD text layer.
        /// </summary>
        private static System.Collections.Generic.List<string> DeclaredXformOps(
            string layer, string primPath)
        {
            var names = new System.Collections.Generic.List<string>();
            var openedAt = new System.Collections.Generic.List<int>();
            var ops = new System.Collections.Generic.List<string>();
            string? pending = null;
            int depth = 0;
            bool collecting = false;

            foreach (string line in layer.Split('\n'))
            {
                string text = line.Trim();
                bool inTarget = names.Count > 0 &&
                    string.Equals("/" + string.Join("/", names), primPath, StringComparison.Ordinal);

                if (text.StartsWith("def ", StringComparison.Ordinal) ||
                    text.StartsWith("over ", StringComparison.Ordinal) ||
                    text.StartsWith("class ", StringComparison.Ordinal))
                {
                    pending = QuotedTokens(text).FirstOrDefault();
                }

                // The op list may wrap over several lines, and the declaration itself
                // contains a bracket pair ("uniform token[]"), so only the text after
                // the assignment decides whether the list is already closed.
                if (inTarget && text.Contains("xformOpOrder", StringComparison.Ordinal))
                {
                    int assign = text.IndexOf('=', StringComparison.Ordinal);
                    string tail = assign >= 0 ? text[(assign + 1)..] : text;
                    ops.AddRange(QuotedTokens(tail));
                    collecting = !tail.Contains(']', StringComparison.Ordinal);
                }
                else if (collecting)
                {
                    ops.AddRange(QuotedTokens(text));
                    collecting = !text.Contains(']', StringComparison.Ordinal);
                }

                foreach (char c in line)
                {
                    if (c == '{')
                    {
                        depth++;
                        if (pending != null)
                        {
                            names.Add(pending);
                            openedAt.Add(depth);
                            pending = null;
                        }
                    }
                    else if (c == '}')
                    {
                        if (openedAt.Count > 0 && openedAt[^1] == depth)
                        {
                            names.RemoveAt(names.Count - 1);
                            openedAt.RemoveAt(openedAt.Count - 1);
                        }
                        depth--;
                    }
                }
            }

            return ops;
        }

        /// <summary>
        /// Splits the double-quoted tokens out of a line of USD text.
        /// </summary>
        private static System.Collections.Generic.IEnumerable<string> QuotedTokens(string line)
        {
            string[] parts = line.Split('"');
            for (int i = 1; i < parts.Length; i += 2)
            {
                yield return parts[i];
            }
        }

        private static async Task<OpenUsdConnector.RepresentationInfo?> PumpRepAsync(OpenUsdConnector connector)
        {
            System.Collections.Generic.List<OpenUsdConnector.RepresentationInfo> all =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None).ConfigureAwait(false);
            return all.Find(r => r.PrimPath == FirstPumpPrim);
        }

        private static async Task<bool> PollAsync(Func<bool> condition, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return true;
                }
                await Task.Delay(250).ConfigureAwait(false);
            }
            return condition();
        }

        [Test]
        public async Task ServedAssetsAreFetchedVerifiedAndCachedAsync()
        {
            // §5.15 asset content delivery: the server serves its USD layer closure
            // (Plant.usda RootLayer + pump.usda) via Part 5 FileType;
            // the connector streams, verifies each digest, and caches them locally.
            await using var connector = new OpenUsdConnector(m_session!, new MockUsdSink());
            string cacheDir = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "PumpAssetCache", System.IO.Path.GetRandomFileName());
            try
            {
                System.Collections.Generic.List<OpenUsdConnector.FetchedAsset> assets =
                    await connector.FetchServedAssetsAsync(cacheDir, CancellationToken.None).ConfigureAwait(false);

                OpenUsdConnector.FetchedAsset? root = assets.Find(a => a.Kind == OpenUsdAssetKind.RootLayer);
                foreach (OpenUsdConnector.FetchedAsset asset in assets)
                {
                    using System.IO.Stream embedded = typeof(global::Pumps.PumpNodeManager).Assembly
                        .GetManifestResourceStream(asset.Identifier)!;
                    using var expected = new System.IO.MemoryStream();
                    await embedded.CopyToAsync(expected).ConfigureAwait(false);
                    Assert.That(System.IO.File.ReadAllBytes(asset.LocalPath), Is.EqualTo(expected.ToArray()));
                }
                Assert.Multiple(() =>
                {
                    Assert.That(assets, Has.Count.EqualTo(2), "Expected 2 served layers.");
                    Assert.That(assets.Exists(a => a.Identifier == "Plant.usda" &&
                        a.Kind == OpenUsdAssetKind.RootLayer), Is.True, "Plant.usda RootLayer not served.");
                    Assert.That(assets.Exists(a => a.Identifier == "pump.usda"), Is.True, "pump.usda not served.");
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
