// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.OpenUsd;
using Opc.Ua.OpenUsd.Client;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.OpenUsd.Tests;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Tests;
using Opc.Ua.XRegistry;
using SiteComposition;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Di.Tests
{
    /// <summary>
    /// Exercises exact remote selection with independently signed loopback servers.
    /// </summary>
    [TestFixture]
    [Category("Pumps")]
    [Category("OpenUsd")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class SiteFederationE2eTests
    {
        private const string ComponentNamespace = "urn:opcua:tests:openusd:remote-components";
        private const string DecoyNamespace = "urn:opcua:tests:openusd:selector-decoys";
        private const string MissingNamespace = "urn:opcua:tests:openusd:missing";
        private const string MatchingApplication = "FederationMatch";
        private const string DecoyApplication = "FederationDecoy";
        private const string SelectedObject = "Selected";
        private const string DeclaredType = "DeclaredMachineType";
        private const string Target = "/Site/PumpHall";
        private const string Property = "selectedReading";
        private static readonly ExpandedNodeId s_selected = new(new NodeId(SelectedObject, 0), ComponentNamespace);
        private static readonly byte[] s_existingLayer = "#usda 1.0\n\ndef Xform \"Existing\" {}\n"u8.ToArray();

        private ITelemetryContext m_telemetry = null!;
        private IHost? m_site;
        private StagedOpenUsdHost? m_mount;
        private ISession? m_siteSession;
        private ApplicationConfiguration m_client = null!;
        private string m_remoteEndpoint = null!;
        private string m_work = null!;

        [OneTimeSetUp]
        public async Task SetUpAsync()
        {
            m_telemetry = DefaultTelemetry.Create(b => b.SetMinimumLevel(LogLevel.Warning));
            m_work = Path.Combine(Path.GetTempPath(), "usd-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(m_work);
            m_remoteEndpoint = $"opc.tcp://localhost:{FreePort()}/federation-device";
            string siteEndpoint = $"opc.tcp://localhost:{FreePort()}/federation-site";
            m_mount = await DiOpenUsdMounts.CreateSiteAsync().ConfigureAwait(false);
            m_site = BuildHost("FedSite", siteEndpoint, secureOnly: true, (services, builder) =>
            {
                services.Configure<SiteCompositionOptions>(options =>
                {
                    options.PumpServerEndpointUrl = m_remoteEndpoint;
                    options.PumpServerUri = ApplicationUri(MatchingApplication);
                    options.PumpComponentId = s_selected;
                });
                services.PostConfigure<OpcUaServerOptions>(options =>
                    options.UserTokenPolicies.Add(new OpcUaUserTokenPolicy { TokenType = UserTokenType.UserName }));
                builder.AddDiOpenUsdMount(m_mount)
                    .AddIdentityAuthenticator<PumpOpenUsdE2eTests.TestUserAuthenticator>()
                    .AddNodeManager<SiteNodeManagerFactory>();
            });
            await StartListeningAsync(m_site).ConfigureAwait(false);
            m_client = await CreateClientAsync().ConfigureAwait(false);
            await TrustLoopbackEndpointAsync(siteEndpoint).ConfigureAwait(false);
            m_siteSession = await OpenAsync(siteEndpoint, secured: true, CancellationToken.None, siteReader: true)
                .ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task TearDownAsync()
        {
            if (m_siteSession != null)
            {
                await m_siteSession.DisposeAsync().ConfigureAwait(false);
            }
            if (m_client?.CertificateManager is IAsyncDisposable manager)
            {
                await manager.DisposeAsync().ConfigureAwait(false);
            }
            if (m_site != null)
            {
                await m_site.StopAsync().ConfigureAwait(false);
                m_site.Dispose();
            }
            if (m_mount != null)
            {
                await m_mount.DisposeAsync().ConfigureAwait(false);
            }
            if (Directory.Exists(m_work))
            {
                Directory.Delete(m_work, recursive: true);
            }
        }

        [Test]
        public async Task SitePublishesExactRemoteObjectIdentityAsync()
        {
            await using var connector = new OpenUsdConnector(m_siteSession!, new MockUsdSink());
            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None).ConfigureAwait(false);
            OpenUsdConnector.ComponentInfo component = reps.Find(r => r.PrimPath == "/Site")!
                .Components.Find(c => c.TargetPrimPath == Target)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(component.Enabled, Is.True);
                Assert.That(component.Cardinality, Is.EqualTo(OpenUsdCardinality.One));
                Assert.That(component.Arc, Is.EqualTo(OpenUsdCompositionArc.Child));
                Assert.That(component.ComponentServerUri, Is.EqualTo(ApplicationUri(MatchingApplication)));
                Assert.That(component.ComponentExpandedNodeId, Is.EqualTo(s_selected));
                Assert.That(component.ComponentEndpointUrl, Is.EqualTo(m_remoteEndpoint));
            }
        }

        [Test]
        public async Task SignedMatchingPeerAuthorsOnlySelectedRootAndTrustedDecoyLeavesLayerUnchangedAsync()
        {
            string path = Path.Combine(m_work, "match.usda");
            var matching = new DeviceObservations();
            using (IHost host = BuildDevice(MatchingApplication, matching, secureOnly: true))
            {
                await StartListeningAsync(host).ConfigureAwait(false);
                try
                {
                    await TrustLoopbackEndpointAsync(m_remoteEndpoint).ConfigureAwait(false);
                    await using OpenUsdConnector connector = WithRemoteFactory(new UsdFileSink(path), OpenSecuredAsync);
                    await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
                    string layer = await WaitForValueAsync(path).ConfigureAwait(false);
                    TestContext.Out.WriteLine(layer);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(layer, Does.Contain("over \"PumpHall\""));
                        Assert.That(layer, Does.Contain("double selectedReading = 17"));
                        Assert.That(layer, Does.Not.Contain("otherReading"));
                        Assert.That(matching.SelectedReads, Is.GreaterThan(0));
                        Assert.That(matching.OtherReads, Is.Zero);
                    }
                }
                finally
                {
                    await host.StopAsync().ConfigureAwait(false);
                }
            }

            var decoy = new DeviceObservations();
            using IHost decoyHost = BuildDevice(DecoyApplication, decoy, secureOnly: true);
            await StartListeningAsync(decoyHost).ConfigureAwait(false);
            try
            {
                await TrustLoopbackEndpointAsync(m_remoteEndpoint).ConfigureAwait(false);
                string decoyPath = Path.Combine(m_work, "decoy.usda");
                File.WriteAllBytes(decoyPath, s_existingLayer);
                string? connectedPeer = null;
                var sink = new CountingSink(new UsdFileSink(decoyPath));
                await using OpenUsdConnector connector = WithRemoteFactory(sink, async (endpoint, ct) =>
                {
                    ISession opened = await OpenSecuredAsync(endpoint, ct).ConfigureAwait(false);
                    connectedPeer = opened.ConfiguredEndpoint.Description.Server.ApplicationUri;
                    return opened;
                });
                await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(connectedPeer, Is.EqualTo(ApplicationUri(DecoyApplication)));
                    Assert.That(decoy.SelectedReads, Is.Zero);
                    Assert.That(decoy.OtherReads, Is.Zero);
                    Assert.That(sink.Edits, Is.Zero);
                    Assert.That(File.ReadAllBytes(decoyPath), Is.EqualTo(s_existingLayer));
                }
            }
            finally
            {
                await decoyHost.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task NoneOnlyEndpointDoesNotOpenSessionOrAuthorRemoteLayerAsync()
        {
            var observations = new DeviceObservations();
            using IHost host = BuildDevice(MatchingApplication, observations, secureOnly: false);
            await StartListeningAsync(host).ConfigureAwait(false);
            try
            {
                string path = Path.Combine(m_work, "none.usda");
                File.WriteAllBytes(path, s_existingLayer);
                bool opened = false;
                var sink = new CountingSink(new UsdFileSink(path));
                await using OpenUsdConnector connector = WithRemoteFactory(sink, async (endpoint, ct) =>
                {
                    ISession session = await OpenSecuredAsync(endpoint, ct).ConfigureAwait(false);
                    opened = true;
                    return session;
                });
                await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(opened, Is.False);
                    Assert.That(observations.SelectedReads, Is.Zero);
                    Assert.That(sink.Edits, Is.Zero);
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(s_existingLayer));
                }
            }
            finally
            {
                await host.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task MissingRouteLeavesExistingStageUnchangedAsync()
        {
            string path = Path.Combine(m_work, "no-route.usda");
            File.WriteAllBytes(path, s_existingLayer);
            await using var connector = new OpenUsdConnector(m_siteSession!, new UsdFileSink(path));
            await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(s_existingLayer));
        }

        [TestCase("missing representation")]
        [TestCase("ambiguous representation")]
        [TestCase("disabled duplicate key")]
        public async Task InvalidRemoteSelectionLeavesExistingStageUnchangedAsync(string scenario)
        {
            StatusCode status = scenario switch
            {
                "missing representation" => StatusCodes.BadNoMatch,
                "ambiguous representation" => StatusCodes.BadTooManyMatches,
                "disabled duplicate key" => StatusCodes.BadConfigurationError,
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            };
            var observations = new DeviceObservations { Scenario = scenario };
            using var logs = new RecordingLoggerProvider(LogLevel.Warning);
            m_telemetry.LoggerFactory.AddProvider(logs);
            using IHost host = BuildDevice(MatchingApplication, observations, secureOnly: true);
            await StartListeningAsync(host).ConfigureAwait(false);
            try
            {
                await TrustLoopbackEndpointAsync(m_remoteEndpoint).ConfigureAwait(false);
                string path = Path.Combine(m_work, scenario + ".usda");
                File.WriteAllBytes(path, s_existingLayer);
                var sink = new CountingSink(new UsdFileSink(path));
                await using OpenUsdConnector connector = WithRemoteFactory(sink, OpenSecuredAsync);
                await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(logs.Records.Any(record =>
                        record.CategoryName == typeof(OpenUsdConnector).FullName &&
                        record.Exception is ServiceResultException error &&
                        error.StatusCode == status &&
                        (scenario != "missing representation" ||
                            record.Message.Contains("is Unresolved", StringComparison.Ordinal))), Is.True,
                        string.Join(Environment.NewLine, logs.Records.Select(r => $"{r.Message}: {r.Exception}")));
                    Assert.That(sink.Edits, Is.Zero);
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(s_existingLayer));
                    Assert.That(observations.SelectedReads, Is.GreaterThan(0));
                    Assert.That(observations.OtherReads, Is.Zero);
                }
            }
            finally
            {
                await host.StopAsync().ConfigureAwait(false);
            }
        }

        [TestCase("qualified")]
        [TestCase("many")]
        [TestCase("URI only")]
        [TestCase("Object only")]
        [TestCase("endpoint only")]
        [TestCase("URI and endpoint")]
        [TestCase("Object and endpoint")]
        [TestCase("empty identities")]
        [TestCase("missing identity namespace")]
        [TestCase("nonzero server index")]
        [TestCase("local reference")]
        [TestCase("local browse path")]
        [TestCase("wrong AddIn")]
        [TestCase("wrong type")]
        [TestCase("unavailable namespace")]
        [TestCase("missing type")]
        [TestCase("missing AddIn")]
        [TestCase("null AddIn")]
        [TestCase("duplicate sibling")]
        public async Task RemoteDescriptorSelectionUsesOnlyQualifiedSelectorsAsync(string scenario)
        {
            var descriptor = new DeviceObservations { Descriptor = scenario, Endpoint = m_remoteEndpoint };
            var device = new DeviceObservations
            {
                Scenario = scenario is "qualified" or "null AddIn" ? "ambiguous representation" : scenario,
                SelectorDecoys = true
            };
            string primaryUrl = $"opc.tcp://localhost:{FreePort()}/federation-selectors";
            using IHost primaryHost = BuildHost("FedSelectors", primaryUrl, secureOnly: false, (services, builder) =>
            {
                services.AddSingleton(descriptor);
                builder.AddNodeManager<RemoteDeviceFactory>();
            });
            using IHost remoteHost = BuildDevice(MatchingApplication, device, secureOnly: true);
            await StartListeningAsync(primaryHost).ConfigureAwait(false);
            await StartListeningAsync(remoteHost).ConfigureAwait(false);
            try
            {
                await using ISession primary = await OpenAsync(primaryUrl, secured: false, CancellationToken.None)
                    .ConfigureAwait(false);
                await TrustLoopbackEndpointAsync(m_remoteEndpoint).ConfigureAwait(false);
                using var logs = new RecordingLoggerProvider(LogLevel.Warning);
                ITelemetryContext telemetry = DefaultTelemetry.Create(
                    builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Warning));
                string path = Path.Combine(m_work, scenario + "-selectors.usda");
                File.WriteAllBytes(path, s_existingLayer);
                var sink = new CountingSink(new UsdFileSink(path));
                if (scenario is "local reference" or "local browse path")
                {
                    await using OpenUsdConnector baseline = WithRemoteFactory(sink, OpenSecuredAsync);
                    await baseline.StartAsync(CancellationToken.None).ConfigureAwait(false);
                    _ = await WaitForValueAsync(path).ConfigureAwait(false);
                }
                byte[] before = File.ReadAllBytes(path);
                int baselineEdits = sink.Edits;
                int opened = 0;
                await using OpenUsdConnector connector = WithRemoteFactory(sink, async (endpoint, ct) =>
                {
                    ISession session = await OpenSecuredAsync(endpoint, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref opened);
                    int sourceIndex = primary.NamespaceUris.GetIndex(ComponentNamespace);
                    Assert.That(session.NamespaceUris.GetIndex(ComponentNamespace), Is.Not.EqualTo(sourceIndex));
                    Assert.That(session.NamespaceUris.GetString((uint)sourceIndex), Is.EqualTo(DecoyNamespace));
                    return session;
                }, primary, telemetry);
                await connector.StartAsync(CancellationToken.None).ConfigureAwait(false);
                if (scenario == "empty identities")
                {
                    string layer = File.ReadAllText(path);
                    TestContext.Out.WriteLine(layer);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(opened, Is.Zero);
                        Assert.That(sink.Edits, Is.EqualTo(1));
                        Assert.That(layer, Does.Contain("over \"PumpHall\""));
                        Assert.That(layer, Does.Not.Contain("selectedReading"));
                    }
                    return;
                }
                if (scenario == "qualified")
                {
                    string layer = await WaitForValueAsync(path).ConfigureAwait(false);
                    TestContext.Out.WriteLine(layer);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(layer, Does.Contain("double selectedReading = 17"));
                        Assert.That(layer, Does.Not.Contain("alternativeReading"));
                        Assert.That(device.DecoySelectorReads, Is.Zero);
                    }
                    return;
                }

                StatusCode status = scenario switch
                {
                    "unavailable namespace" => StatusCodes.BadNoMatch,
                    "missing type" or "missing AddIn" => StatusCodes.BadNodeIdUnknown,
                    "null AddIn" => StatusCodes.BadTooManyMatches,
                    _ => StatusCodes.BadConfigurationError
                };
                int expectedOpens = scenario is "many" or "URI only" or "Object only" or "endpoint only" or
                    "URI and endpoint" or "Object and endpoint" or "missing identity namespace" or
                    "nonzero server index" or "local reference" or "local browse path" ? 0 : 1;
                bool unresolved = scenario is "unavailable namespace" or "missing type" or "missing AddIn";
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(logs.Records.Any(record =>
                        record.Exception is ServiceResultException ex &&
                        ex.StatusCode == status &&
                        (!unresolved || record.Message.Contains("is Unresolved", StringComparison.Ordinal))), Is.True,
                        string.Join(Environment.NewLine, logs.Records.Select(r => $"{r.Message}: {r.Exception}")));
                    Assert.That(opened, Is.EqualTo(expectedOpens));
                    Assert.That(device.OtherReads, Is.Zero);
                    Assert.That(device.DecoySelectorReads, Is.Zero);
                    Assert.That(sink.Edits, Is.EqualTo(baselineEdits));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
                }
            }
            finally
            {
                await remoteHost.StopAsync().ConfigureAwait(false);
                await primaryHost.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ConnectionLostDuringAdmissionDoesNotAuthorAsync()
        {
            var selection = new SelectionGate();
            using IHost host = BuildDevice(
                MatchingApplication, new DeviceObservations { Gate = selection }, secureOnly: true);
            await StartListeningAsync(host).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await TrustLoopbackEndpointAsync(m_remoteEndpoint).ConfigureAwait(false);
                string path = Path.Combine(m_work, "lost-channel.usda");
                File.WriteAllBytes(path, s_existingLayer);
                ITransportChannel? channel = null;
                var sink = new CountingSink(new UsdFileSink(path));
                await using OpenUsdConnector connector = WithRemoteFactory(sink, async (endpoint, ct) =>
                {
                    ISession opened = await OpenSecuredAsync(endpoint, ct).ConfigureAwait(false);
                    channel = opened.TransportChannel;
                    return opened;
                });
                Task starting = connector.StartAsync(timeout.Token);
                try
                {
                    await selection.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(30), timeout.Token)
                        .ConfigureAwait(false);
                    await channel!.CloseAsync(timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    selection.Release.TrySetResult(true);
                    await starting.ConfigureAwait(false);
                }
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(sink.Edits, Is.Zero);
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(s_existingLayer));
                }
            }
            finally
            {
                await host.StopAsync().ConfigureAwait(false);
            }
        }

        private OpenUsdConnector WithRemoteFactory(
            IUsdSink sink, Func<string, CancellationToken, Task<ISession>> open, ISession? primary = null,
            ITelemetryContext? telemetry = null)
        {
            return new OpenUsdConnector(primary ?? m_siteSession!, sink, new OpenUsdConnectorOptions
            {
                RemoteSessionFactory = open,
                PublishingIntervalMilliseconds = 50,
                SamplingIntervalMilliseconds = 50
            }, telemetry ?? m_telemetry);
        }

        private static async Task<string> WaitForValueAsync(string path)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!timeout.IsCancellationRequested)
            {
                if (File.Exists(path))
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream);
                    string layer = await reader.ReadToEndAsync().ConfigureAwait(false);
                    if (layer.Contains(Property, StringComparison.Ordinal) &&
                        layer.AsSpan().TrimEnd() is [.., '}'])
                    {
                        return layer;
                    }
                }
                await Task.Delay(50, timeout.Token).ConfigureAwait(false);
            }
            throw new InvalidOperationException("The selected remote binding did not publish its value.");
        }

        private IHost BuildDevice(string app, DeviceObservations observations, bool secureOnly)
        {
            return BuildHost(app, m_remoteEndpoint, secureOnly, (services, builder) =>
            {
                services.AddSingleton(observations);
                builder.AddNodeManager<RemoteDeviceFactory>();
            });
        }

        private static async Task StartListeningAsync(IHost host)
        {
            using var logs = new RecordingLoggerProvider(LogLevel.Information);
            host.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
            await host.StartAsync().ConfigureAwait(false);
            Task? execution = host.Services.GetServices<IHostedService>().OfType<BackgroundService>()
                .Single().ExecuteTask;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!timeout.IsCancellationRequested)
            {
                if (logs.Records.Any(record => record.EventId.Name == "OPCUAServerListeningAtEndpoint"))
                {
                    return;
                }
                if (execution?.IsCompleted == true)
                {
                    await execution.ConfigureAwait(false);
                    break;
                }
                await Task.Delay(25).ConfigureAwait(false);
            }
            throw new InvalidOperationException("The fixture server did not start listening." +
                Environment.NewLine +
                string.Join(Environment.NewLine, logs.Records.Select(r => r.Message)));
        }

        private IHost BuildHost(
            string app, string endpoint, bool secureOnly, Action<IServiceCollection, IOpcUaServerBuilder> configure)
        {
            HostApplicationBuilder builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            IOpcUaServerBuilder server = builder.Services.AddOpcUa().AddServer(options =>
            {
                options.ApplicationName = app;
                options.ApplicationUri = ApplicationUri(app);
                options.PkiRoot = Path.Combine(m_work, app);
                options.AutoAcceptUntrustedCertificates = true;
                options.IncludeSignAndEncryptPolicies = secureOnly;
                options.IncludeUnsecurePolicyNone = !secureOnly;
                options.EndpointUrls.Add(endpoint);
            });
            configure(builder.Services, server);
            return builder.Build();
        }

        private async Task<ApplicationConfiguration> CreateClientAsync()
        {
            string pki = Path.Combine(m_work, "client");
            var configuration = new ApplicationConfiguration(m_telemetry)
            {
                ApplicationName = "FedClient",
                ApplicationType = ApplicationType.Client,
                ApplicationUri = ApplicationUri("FedClient"),
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = Path.Combine(pki, "own"),
                        SubjectName = "CN=FedClient"
                    },
                    TrustedIssuerCertificates = MakeStore("issuer"),
                    TrustedPeerCertificates = MakeStore("trusted"),
                    RejectedCertificateStore = MakeStore("rejected")
                },
                TransportQuotas = new TransportQuotas { OperationTimeout = 5000 },
                ClientConfiguration = new ClientConfiguration()
            };
            await configuration.ValidateAsync(ApplicationType.Client).ConfigureAwait(false);
            var instance = new Configuration.ApplicationInstance(configuration, m_telemetry);
            await instance.CheckApplicationInstanceCertificatesAsync(true).ConfigureAwait(false);
            return configuration;

            CertificateTrustList MakeStore(string name)
            {
                return new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pki, name)
                };
            }
        }

        private async Task TrustLoopbackEndpointAsync(string endpoint)
        {
            EndpointDescription selected = await DiscoverAsync(endpoint, secured: true, CancellationToken.None)
                .ConfigureAwait(false);
            using Certificate certificate = Certificate.FromRawData(selected.ServerCertificate.ToArray());
            using ICertificateStore store = m_client.SecurityConfiguration.TrustedPeerCertificates
                .OpenStore(m_telemetry);
            using CertificateCollection existing = await store.FindByThumbprintAsync(certificate.Thumbprint)
                .ConfigureAwait(false);
            if (existing.Count == 0)
            {
                await store.AddAsync(certificate).ConfigureAwait(false);
            }
        }

        private Task<ISession> OpenSecuredAsync(string endpoint, CancellationToken ct)
        {
            return OpenAsync(endpoint, secured: true, ct);
        }

        private async Task<ISession> OpenAsync(
            string endpoint, bool secured, CancellationToken ct, bool siteReader = false)
        {
            EndpointDescription description = await DiscoverAsync(endpoint, secured, ct).ConfigureAwait(false);
            if (siteReader && description.SecurityMode != MessageSecurityMode.SignAndEncrypt)
            {
                throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed);
            }
            var configured = new ConfiguredEndpoint(null, description, EndpointConfiguration.Create(m_client));
            UserIdentity identity = siteReader
                ? new UserIdentity(PumpOpenUsdE2eTests.TestUserAuthenticator.UserName,
                    System.Text.Encoding.UTF8.GetBytes(PumpOpenUsdE2eTests.TestUserAuthenticator.Password))
                : new UserIdentity(new AnonymousIdentityToken());
            return await new DefaultSessionFactory(m_telemetry).CreateAsync(
                m_client, configured, updateBeforeConnect: false, checkDomain: secured,
                sessionName: "FederationFixture", sessionTimeout: 30000,
                identity: identity, preferredLocales: default, ct: ct)
                .ConfigureAwait(false);
        }

        private async Task<EndpointDescription> DiscoverAsync(string endpoint, bool secured, CancellationToken ct)
        {
            EndpointDescription? result = await CoreClientUtils.SelectEndpointAsync(
                m_client, endpoint, useSecurity: secured, m_telemetry, ct).ConfigureAwait(false);
            return result != null &&
                (!secured || result.SecurityMode is MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt)
                ? result
                : throw ServiceResultException.Create(StatusCodes.BadSecurityChecksFailed, "No secured endpoint.");
        }

        private static string ApplicationUri(string name)
        {
            return $"urn:localhost:opcua:tests:{name}";
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private sealed class DeviceObservations
        {
            public string? Scenario { get; init; }

            public string? Descriptor { get; init; }

            public string? Endpoint { get; init; }

            public bool SelectorDecoys { get; init; }

            public SelectionGate? Gate { get; init; }

            public int SelectedReads;
            public int OtherReads;
            public int DecoySelectorReads;
        }

        private sealed class SelectionGate
        {
            public TaskCompletionSource<bool> ReadEntered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> Release { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class CountingSink(IUsdSink sink) : IUsdSink
        {
            public int Edits => Volatile.Read(ref m_edits);

            public void SetAttribute(string primPath, string propertyName, Variant value)
            {
                Interlocked.Increment(ref m_edits);
                sink.SetAttribute(primPath, propertyName, value);
            }

            public void SetTimeSample(string primPath, string propertyName, DateTime time, Variant value)
            {
                Interlocked.Increment(ref m_edits);
                sink.SetTimeSample(primPath, propertyName, time, value);
            }

            public void ComposePrim(string primPath, OpenUsdCompositionArc arc, string? assetReference, bool active)
            {
                Interlocked.Increment(ref m_edits);
                sink.ComposePrim(primPath, arc, assetReference, active);
            }

            public IDisposable BeginBatch()
            {
                return sink.BeginBatch();
            }

            private int m_edits;
        }

        private static string[] NamespacesFor(DeviceObservations observations)
        {
            return observations.Descriptor == null
                ? [ComponentNamespace, DecoyNamespace, OpenUsd.Namespaces.OpenUSD, XRegistry.Namespaces.xRegistry]
                : [DecoyNamespace, ComponentNamespace, MissingNamespace,
                    OpenUsd.Namespaces.OpenUSD, XRegistry.Namespaces.xRegistry];
        }

        private sealed class RemoteDeviceFactory(DeviceObservations observations) : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => NamespacesFor(observations);

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server, ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<IAsyncNodeManager>(new RemoteDeviceManager(server, configuration, observations));
            }
        }

        private sealed class RemoteDeviceManager(
            INodeProviderContext server, ApplicationConfiguration configuration, DeviceObservations observations) :
            FluentNodeManagerBase(server, configuration, NamespacesFor(observations))
        {
            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                definition.AddNodes(CreatePredefinedNodes);
                definition.Configure(ConfigureRemoteDeviceAsync);
            }

            private static NodeStateCollection CreatePredefinedNodes(ISystemContext context)
            {
                var nodes = new NodeStateCollection();
                nodes.AddOpcUaXRegistry(context);
                nodes.AddOpcUaOpenUsd(context);
                var types = nodes.OfType<BaseTypeState>().ToDictionary(type => type.NodeId);
                var ordered = new NodeStateCollection();
                var indexing = new HashSet<NodeId>();
                foreach (NodeState node in nodes)
                {
                    if (node is BaseTypeState type)
                    {
                        IndexType(type);
                    }
                }
                foreach (NodeState node in nodes)
                {
                    if (node is not BaseTypeState)
                    {
                        ordered.Add(node);
                    }
                }
                return ordered;

                void IndexType(BaseTypeState type)
                {
                    if (!types.Remove(type.NodeId))
                    {
                        return;
                    }
                    indexing.Add(type.NodeId);
                    if (indexing.Contains(type.SuperTypeId))
                    {
                        throw new InvalidOperationException($"Cyclic inheritance for {type.BrowseName}.");
                    }
                    if (types.TryGetValue(type.SuperTypeId, out BaseTypeState? parent))
                    {
                        IndexType(parent);
                    }
                    indexing.Remove(type.NodeId);
                    ordered.Add(type);
                }
            }

            private async ValueTask ConfigureRemoteDeviceAsync(
                AddressSpaceActivationContext activation,
                CancellationToken cancellationToken)
            {
                ushort ns = (ushort)Context.NamespaceUris.GetIndex(OpenUsd.Namespaces.OpenUSD);
                OpenUsdRootState root = SystemContext.CreateInstanceOfOpenUsdRootType(
                    null!, new QualifiedName("OpenUSD", ns));
                root.NodeId = new NodeId("FederationRoot", ns);
                root.AddReference(Ua.ReferenceTypeIds.HasComponent, true, Ua.ObjectIds.Server);
                FolderState registry = root.Representations ??
                    root.CreateOrReplaceRepresentations(SystemContext, null!);
                FolderState stages = root.Stages ?? root.CreateOrReplaceStages(SystemContext, null!);
                OpenUsdStageState stage = SystemContext.CreateInstanceOfOpenUsdStageType(
                    stages, new QualifiedName("DeviceStage", ns));
                stage.ReferenceTypeId = Ua.ReferenceTypeIds.Organizes;
                stages.AddChild(stage);
                SystemContext.AssignInstanceChildNodeIds(root);
                if (observations.Descriptor is string scenario)
                {
                    await AddDescriptorAsync(scenario, stage, registry, ns, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    if (observations.SelectorDecoys)
                    {
                        await AddTypeAsync(ComponentNamespace, DeclaredType, Ua.ObjectTypeIds.BaseObjectType,
                            cancellationToken).ConfigureAwait(false);
                        await AddTypeAsync(ComponentNamespace, "ConcreteMachineType", InNamespace(
                            DeclaredType, ComponentNamespace), cancellationToken).ConfigureAwait(false);
                        await AddTypeAsync(DecoyNamespace, DeclaredType, Ua.ObjectTypeIds.BaseObjectType,
                            cancellationToken).ConfigureAwait(false);
                    }
                    await AddOwnerAsync(SelectedObject, stage, registry, ns, selected: true, cancellationToken)
                        .ConfigureAwait(false);
                    await AddOwnerAsync("Other", stage, registry, ns, selected: false, cancellationToken)
                        .ConfigureAwait(false);
                }
                await activation.Editor.AddNodeAsync(root, cancellationToken).ConfigureAwait(false);
            }

            public override async ValueTask ReadAsync(
                OperationContext context, double maxAge, ReadOnlyMemory<ReadOperation> operations,
                CancellationToken cancellationToken = default)
            {
                if (observations.Gate is SelectionGate gate)
                {
                    NodeId selected = InNamespace(SelectedObject, ComponentNamespace);
                    for (int i = 0; i < operations.Length; i++)
                    {
                        if (operations.Span[i].Request.NodeId == selected)
                        {
                            gate.ReadEntered.TrySetResult(true);
                            await gate.Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                                .ConfigureAwait(false);
                            break;
                        }
                    }
                }
                await base.ReadAsync(context, maxAge, operations, cancellationToken).ConfigureAwait(false);
            }

            private NodeId InNamespace(string name, string uri)
            {
                return new(name, (ushort)Context.NamespaceUris.GetIndex(uri));
            }

            private async Task AddTypeAsync(string uri, string name, NodeId parent, CancellationToken ct)
            {
                NodeId id = InNamespace(name, uri);
                var type = new BaseObjectTypeState
                {
                    NodeId = id,
                    BrowseName = new QualifiedName(name, id.NamespaceIndex),
                    DisplayName = new LocalizedText(name),
                    SuperTypeId = parent
                };
                if (uri == DecoyNamespace)
                {
                    type.OnReadNodeClass = (ISystemContext _, NodeState _, ref NodeClass _) =>
                    {
                        Interlocked.Increment(ref observations.DecoySelectorReads);
                        return ServiceResult.Good;
                    };
                }
                await AddressSpace.AddNodeAsync(type, ct).ConfigureAwait(false);
            }

            private async Task AddDescriptorAsync(
                string scenario, OpenUsdStageState stage, FolderState registry, ushort ns, CancellationToken ct)
            {
                NodeId id = InNamespace("Site", ComponentNamespace);
                var site = new BaseObjectState(null)
                {
                    NodeId = id,
                    BrowseName = new QualifiedName("Site", id.NamespaceIndex),
                    DisplayName = new LocalizedText("Site"),
                    TypeDefinitionId = Ua.ObjectTypeIds.BaseObjectType
                };
                OpenUsdRepresentationState rep = SystemContext.CreateRepresentation(site, stage.NodeId, "/Site", ns);
                rep.NodeId = InNamespace("SiteRepresentation", ComponentNamespace);
                SystemContext.AssignInstanceChildNodeIds(rep);
                OpenUsdComponentBindingState binding = rep.AddComponentBinding(
                    SystemContext, ns, "Remote", scenario switch
                    {
                        "URI only" or "URI and endpoint" or "endpoint only" or "empty identities" =>
                            ExpandedNodeId.Null,
                        "missing identity namespace" => new ExpandedNodeId(
                            InNamespace(SelectedObject, ComponentNamespace)),
                        "nonzero server index" => new ExpandedNodeId(
                            new NodeId(SelectedObject, 0), ComponentNamespace, serverIndex: 1),
                        _ => s_selected
                    },
                    Guid.NewGuid(), scenario == "many" ? OpenUsdCardinalityEnum.Many : OpenUsdCardinalityEnum.One,
                    OpenUsdCompositionArcEnum.Child, Target,
                    componentServerUri: scenario is "Object only" or "Object and endpoint" or "endpoint only" or
                        "empty identities" ? null : ApplicationUri(MatchingApplication),
                    componentEndpointUrl: scenario is "URI only" or "Object only" or "empty identities"
                        ? null : observations.Endpoint,
                    componentRepresentation: scenario switch
                    {
                        "wrong AddIn" => InNamespace("OtherRepresentation", ComponentNamespace),
                        "null AddIn" => NodeId.Null,
                        "empty identities" => InNamespace("LocalRepresentation", ComponentNamespace),
                        "missing AddIn" => InNamespace("UnavailableRepresentation", ComponentNamespace),
                        _ => InNamespace("SelectedRepresentation", ComponentNamespace)
                    },
                    componentTypeDefinition: scenario switch
                    {
                        "wrong type" => Ua.ObjectTypeIds.FolderType,
                        "unavailable namespace" => InNamespace(DeclaredType, MissingNamespace),
                        "missing type" => InNamespace("UnavailableType", ComponentNamespace),
                        "empty identities" => NodeId.Null,
                        _ => InNamespace(DeclaredType, ComponentNamespace)
                    });
                if (scenario == "empty identities")
                {
                    binding.CreateOrReplaceComponentServerUri(
                        SystemContext, SystemContext.CreateOpenUsdComponentBindingType_ComponentServerUri(
                            binding, forInstance: true)).Value = string.Empty;
                    binding.CreateOrReplaceComponentEndpointUrl(
                        SystemContext, SystemContext.CreateOpenUsdComponentBindingType_ComponentEndpointUrl(
                            binding, forInstance: true)).Value = string.Empty;
                    var identity = new PropertyState<ExpandedNodeId>.Implementation<VariantBuilder>(binding)
                    {
                        BrowseName = new QualifiedName("ComponentExpandedNodeId", ns),
                        DisplayName = new LocalizedText("ComponentExpandedNodeId"),
                        ReferenceTypeId = Ua.ReferenceTypeIds.HasProperty,
                        TypeDefinitionId = Ua.VariableTypeIds.PropertyType,
                        DataType = Ua.DataTypeIds.ExpandedNodeId,
                        ValueRank = ValueRanks.Scalar,
                        Value = ExpandedNodeId.Null
                    };
                    binding.AddChild(identity);
                    SystemContext.AssignInstanceChildNodeIds(binding, binding.NodeId);
                }
                if (scenario == "null AddIn")
                {
                    binding.CreateOrReplaceComponentRepresentation(
                        SystemContext, SystemContext.CreateOpenUsdComponentBindingType_ComponentRepresentation(
                            binding, forInstance: true)).Value = NodeId.Null;
                }
                if (scenario == "local reference")
                {
                    binding.CreateOrReplaceComponentReferenceType(
                        SystemContext, SystemContext.CreateOpenUsdComponentBindingType_ComponentReferenceType(
                            binding, forInstance: true)).Value = Ua.ReferenceTypeIds.HasComponent;
                }
                if (scenario == "local browse path")
                {
                    binding.CreateOrReplaceComponentBrowsePath(
                        SystemContext, SystemContext.CreateOpenUsdComponentBindingType_ComponentBrowsePath(
                            binding, forInstance: true)).Value = new RelativePath
                            {
                                Elements = [new RelativePathElement
                                {
                                    ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent,
                                    TargetName = new QualifiedName("LocalDecoy", id.NamespaceIndex)
                                }]
                            };
                }
                if (scenario is "empty identities" or "local browse path" or "local reference")
                {
                    NodeId localId = InNamespace("LocalDecoy", ComponentNamespace);
                    var local = new BaseObjectState(site)
                    {
                        NodeId = localId,
                        BrowseName = new QualifiedName("LocalDecoy", localId.NamespaceIndex),
                        DisplayName = new LocalizedText("LocalDecoy"),
                        ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent,
                        TypeDefinitionId = Ua.ObjectTypeIds.BaseObjectType
                    };
                    site.AddChild(local);
                    OpenUsdRepresentationState localRep =
                        SystemContext.CreateRepresentation(local, stage.NodeId, "/Site/LocalDecoy", ns);
                    localRep.NodeId = InNamespace("LocalRepresentation", ComponentNamespace);
                    SystemContext.AssignInstanceChildNodeIds(localRep);
                    if (scenario == "empty identities")
                    {
                        localRep.RegisterInDiscovery(registry);
                    }
                }
                rep.RegisterInDiscovery(registry);
                await AddressSpace.AddNodeAsync(site, ct).ConfigureAwait(false);
            }

            private async Task AddOwnerAsync(
                string name, OpenUsdStageState stage, FolderState registry, ushort ns, bool selected,
                CancellationToken ct)
            {
                ushort instances = (ushort)Context.NamespaceUris.GetIndex(ComponentNamespace);
                var owner = new BaseObjectState(null)
                {
                    NodeId = new NodeId(name, instances),
                    BrowseName = new QualifiedName(name, instances),
                    DisplayName = new LocalizedText(name),
                    TypeDefinitionId = observations.SelectorDecoys && selected
                        ? InNamespace("ConcreteMachineType", ComponentNamespace)
                        : Ua.ObjectTypeIds.BaseObjectType
                };
                owner.OnReadNodeClass = (ISystemContext _, NodeState _, ref NodeClass _) =>
                {
                    if (selected)
                    {
                        Interlocked.Increment(ref observations.SelectedReads);
                    }
                    else
                    {
                        Interlocked.Increment(ref observations.OtherReads);
                    }
                    return ServiceResult.Good;
                };
                var signal = new BaseDataVariableState<double>.Implementation<VariantBuilder>(owner)
                {
                    NodeId = new NodeId(name + "Reading", instances),
                    BrowseName = new QualifiedName("Reading", instances),
                    DisplayName = new LocalizedText("Reading"),
                    ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent,
                    TypeDefinitionId = Ua.VariableTypeIds.BaseDataVariableType,
                    DataType = Ua.DataTypeIds.Double,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                    Value = selected ? 17 : 98
                };
                owner.AddChild(signal);
                if (selected && observations.Scenario == "missing representation")
                {
                    await AddressSpace.AddNodeAsync(owner, ct).ConfigureAwait(false);
                    return;
                }
                string prim = "/" + name;
                OpenUsdRepresentationState representation =
                    SystemContext.CreateRepresentation(owner, stage.NodeId, prim, ns);
                representation.NodeId = new NodeId(name + "Representation", instances);
                SystemContext.AssignInstanceChildNodeIds(representation);
                var key = Guid.NewGuid();
                representation.AddLiveBinding(
                    SystemContext, ns, stage.NodeId, "Reading", key, signal.NodeId, prim,
                    selected ? Property : "otherReading", "double", OpenUsdRenderTargetKindEnum.Custom, 1);
                if (selected && observations.Scenario == "disabled duplicate key")
                {
                    OpenUsdLiveBindingState duplicate = representation.AddLiveBinding(
                        SystemContext, ns, stage.NodeId, "Disabled", key, signal.NodeId, prim,
                        "disabledReading", "double", OpenUsdRenderTargetKindEnum.Custom, 1);
                    duplicate.CreateOrReplaceEnabled(SystemContext, null!).Value = false;
                    SystemContext.AssignInstanceChildNodeIds(duplicate, duplicate.NodeId);
                }
                representation.RegisterInDiscovery(registry);
                if ((selected && observations.Scenario is "ambiguous representation" or "duplicate sibling") ||
                    (!selected && observations.SelectorDecoys))
                {
                    OpenUsdRepresentationState alternative = SystemContext.CreateRepresentation(
                        owner, stage.NodeId, "/Alternative", ns);
                    alternative.NodeId = selected
                        ? InNamespace("AlternativeRepresentation", ComponentNamespace)
                        : InNamespace("SelectedRepresentation", DecoyNamespace);
                    alternative.BrowseName = new QualifiedName("Alternative", ns);
                    SystemContext.AssignInstanceChildNodeIds(alternative);
                    bool duplicate = selected && observations.Scenario == "duplicate sibling";
                    OpenUsdLiveBindingState alternate = alternative.AddLiveBinding(
                        SystemContext, ns, stage.NodeId, "Alternative", duplicate ? key : Guid.NewGuid(),
                        signal.NodeId, "/Alternative",
                        "alternativeReading", "double", OpenUsdRenderTargetKindEnum.Custom, 1);
                    if (duplicate)
                    {
                        alternate.CreateOrReplaceEnabled(SystemContext, null!).Value = false;
                        SystemContext.AssignInstanceChildNodeIds(alternate, alternate.NodeId);
                    }
                    if (!selected)
                    {
                        alternative.OnReadNodeClass = (ISystemContext _, NodeState _, ref NodeClass _) =>
                        {
                            Interlocked.Increment(ref observations.DecoySelectorReads);
                            return ServiceResult.Good;
                        };
                    }
                    alternative.RegisterInDiscovery(registry);
                }
                await AddressSpace.AddNodeAsync(owner, ct).ConfigureAwait(false);
            }
        }
    }
}
