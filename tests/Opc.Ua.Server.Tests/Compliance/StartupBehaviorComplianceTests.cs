// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Configuration;
using Opc.Ua.Lds.Server;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Startup and initialization behaviour of the reference server (Server
    /// test suite, Behavior Testing / Startup and Initialization, cases 9.1-*):
    /// the server starts, listens only on its configured endpoints, accepts
    /// clients and reports ServerState Running; it registers with a discovery
    /// server and still starts when none is reachable; it keeps its
    /// certificate and trust list across a restart; it starts with an
    /// expired certificate (and says so in its endpoints), creates a missing
    /// certificate, and refuses a missing configuration file.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Compliance")]
    [NonParallelizable]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class StartupBehaviorComplianceTests
    {

        private ITelemetryContext m_telemetry = null!;
        private string m_root = null!;
        private readonly List<Func<Task>> m_cleanup = [];

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            for (int ii = m_cleanup.Count - 1; ii >= 0; ii--)
            {
                await m_cleanup[ii]().ConfigureAwait(false);
            }
            m_cleanup.Clear();
            try
            {
                Directory.Delete(m_root, true);
            }
            catch (IOException)
            {
                // best effort
            }
            catch (UnauthorizedAccessException)
            {
                // best effort
            }
        }

        /// <summary>
        /// 9.1-001, 9.1-003, 9.1-006: the server starts without error, accepts
        /// a client connection and reports ServerState Running with a start
        /// time in the past.
        /// </summary>
        [Test]
        [Property("Compliance", "Startup and Initialization | 9.1-001")]
        [Property("Compliance", "Startup and Initialization | 9.1-003")]
        [Property("Compliance", "Startup and Initialization | 9.1-006")]
        public async Task ServerStartsAcceptsClientsAndReportsRunningAsync()
        {
            ServerFixture<ReferenceServer> server = await StartServerAsync("server").ConfigureAwait(false);
            Client.ISession session = await ConnectAsync(server, SecurityPolicies.None).ConfigureAwait(false);

            DataValue status = await session.ReadValueAsync(VariableIds.Server_ServerStatus).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(status.StatusCode), Is.True, status.StatusCode.ToString());
            ServerStatusDataType serverStatus = null!;
            Assert.That(status.WrappedValue.TryGetStructure(out serverStatus!), Is.True);
            Assert.That(serverStatus.State, Is.EqualTo(ServerState.Running));
            Assert.That(serverStatus.StartTime.ToDateTime(), Is.LessThanOrEqualTo(DateTime.UtcNow));
            Assert.That(serverStatus.BuildInfo.ProductUri, Is.Not.Empty);
        }

        /// <summary>
        /// 9.1-002: every endpoint the server advertises is on a configured
        /// base address and every configured base address is advertised.
        /// (That no undocumented port is open needs a netstat of the host
        /// process and is left to the lab.)
        /// </summary>
        [Test]
        [Property("Compliance", "Startup and Initialization | 9.1-002")]
        public async Task ServerListensOnlyOnConfiguredEndpointsAsync()
        {
            ServerFixture<ReferenceServer> server = await StartServerAsync("server").ConfigureAwait(false);
            string[] baseAddresses = [.. server.Config.ServerConfiguration!.BaseAddresses];
            ClientFixture client = await CreateClientAsync().ConfigureAwait(false);

            ArrayOf<EndpointDescription> endpoints = await client
                .GetEndpointsAsync(new Uri(baseAddresses[0]))
                .ConfigureAwait(false);

            Assert.That(endpoints.Count, Is.GreaterThan(0));
            string[] advertised = [.. endpoints.ToArray()!.Select(e => Authority(e.EndpointUrl)).Distinct()];
            string[] configured = [.. baseAddresses.Select(Authority).Distinct()];
            Assert.That(advertised, Is.EquivalentTo(configured),
                "the server advertises exactly its configured base addresses");
            Assert.That(
                endpoints.ToArray()!.All(e => e.Server.DiscoveryUrls.ToArray()!.All(
                    d => configured.Contains(Authority(d)))),
                Is.True,
                "the discovery URLs are on the configured base addresses as well");
        }

        /// <summary>
        /// 9.1-005: unless configured otherwise a server registers with the
        /// discovery server: the default ServerConfiguration has a
        /// registration interval and the LDS endpoint, and a started server
        /// shows up in the LDS's registered servers.
        /// </summary>
        [Test]
        [Property("Compliance", "Startup and Initialization | 9.1-005")]
        [Property("Compliance", "Interoperability | Discovery-ConnectLDS")]
        public async Task ServerRegistersWithDiscoveryServerByDefaultAsync()
        {
            var defaults = new ServerConfiguration();
            Assert.That(defaults.MaxRegistrationInterval, Is.GreaterThan(0),
                "registration with the discovery server is on by default");

            var store = new RegisteredServerStore();
            var lds = new ServerFixture<LdsServer>(t => new LdsServer(t, store)) { AutoAccept = true };
            m_cleanup.Add(async () =>
            {
                await lds.StopAsync().ConfigureAwait(false);
                store.Dispose();
            });
            LdsServer discovery = await lds.StartAsync(Path.Combine(m_root, "lds")).ConfigureAwait(false);
            EndpointDescription registrationEndpoint = discovery.GetEndpoints().ToArray()!.First(e =>
                e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256 &&
                e.SecurityMode == MessageSecurityMode.SignAndEncrypt);

            ServerFixture<ReferenceServer> server = await StartServerAsync("server", configuration =>
            {
                configuration.ServerConfiguration!.MaxRegistrationInterval = defaults.MaxRegistrationInterval;
                configuration.ServerConfiguration.RegistrationEndpoint = registrationEndpoint;
            }).ConfigureAwait(false);
            string applicationUri = server.Config.ApplicationUri!;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!store.Snapshot().Any(e => e.ServerUri == applicationUri))
            {
                await Task.Delay(200, cts.Token).ConfigureAwait(false);
            }

            // Interoperability Discovery-ConnectLDS: a client connects to the
            // LDS and finds the registered server there.
            var endpointConfiguration = EndpointConfiguration.Create();
            endpointConfiguration.OperationTimeout = 10000;
            using DiscoveryClient client = await DiscoveryClient.CreateAsync(
                new Uri(registrationEndpoint.EndpointUrl!),
                endpointConfiguration,
                m_telemetry).ConfigureAwait(false);
            ArrayOf<ApplicationDescription> servers =
                await client.FindServersAsync(default).ConfigureAwait(false);
            Assert.That(servers.ToArray()!.Select(s => s.ApplicationUri), Does.Contain(applicationUri),
                "FindServers on the LDS returns the registered server");
        }

        /// <summary>
        /// 9.1-Err-002: the discovery server is offline. The server still
        /// starts, keeps retrying in the background and serves clients.
        /// </summary>
        [Test]
        [Property("Compliance", "Startup and Initialization | 9.1-Err-002")]
        public async Task ServerStartsWhenDiscoveryServerIsOfflineAsync()
        {
            int closedPort = GetUnusedPort();
            ServerFixture<ReferenceServer> server = await StartServerAsync("server", configuration =>
            {
                configuration.ServerConfiguration!.MaxRegistrationInterval = 1000;
                configuration.ServerConfiguration.RegistrationEndpoint = new EndpointDescription(
                    string.Format(CultureInfo.InvariantCulture, "opc.tcp://localhost:{0}", closedPort));
            }).ConfigureAwait(false);

            // Let a few registration attempts fail.
            await Task.Delay(2500).ConfigureAwait(false);
            Client.ISession session = await ConnectAsync(server, SecurityPolicies.None).ConfigureAwait(false);
            DataValue state = await session.ReadValueAsync(VariableIds.Server_ServerStatus_State).ConfigureAwait(false);
            Assert.That(state.WrappedValue.TryGetValue(out int value), Is.True);
            Assert.That((ServerState)value, Is.EqualTo(ServerState.Running));
        }

        /// <summary>
        /// 9.1-007: the server loads the state it had at its last shutdown:
        /// after a restart it uses the same application certificate, and a
        /// client certificate that was trusted at runtime is still trusted.
        /// </summary>
        [Test]
        [Property("Compliance", "Startup and Initialization | 9.1-007")]
        public async Task ServerRetainsCertificateAndTrustListAcrossRestartAsync()
        {
            ClientFixture client = await CreateClientAsync().ConfigureAwait(false);
            ServerFixture<ReferenceServer> first = await StartServerAsync("server", autoAccept: false)
                .ConfigureAwait(false);
            await AssertSecureConnectFailsAsync(client, first).ConfigureAwait(false);
            await using (ITrustListTransaction transaction = await first.Config.CertificateManager!
                .BeginUpdateAsync(TrustListIdentifier.Peers).ConfigureAwait(false))
            {
                List<Certificate> clientCertificates = LoadOwnCertificates(client.Config);
                try
                {
                    foreach (Certificate certificate in clientCertificates)
                    {
                        await transaction.AddTrustedCertificateAsync(certificate).ConfigureAwait(false);
                    }
                    await transaction.CommitAsync().ConfigureAwait(false);
                }
                finally
                {
                    clientCertificates.ForEach(c => c.Dispose());
                }
            }
            Client.ISession firstSession = await ConnectSecureAsync(client, first).ConfigureAwait(false);
            ByteString firstCertificate = firstSession.ConfiguredEndpoint.Description.ServerCertificate;
            await firstSession.CloseAsync().ConfigureAwait(false);
            await StopAsync(first).ConfigureAwait(false);

            ServerFixture<ReferenceServer> second = await StartServerAsync("server", autoAccept: false)
                .ConfigureAwait(false);
            Client.ISession secondSession = await ConnectSecureAsync(client, second).ConfigureAwait(false);

            Assert.That(secondSession.ConfiguredEndpoint.Description.ServerCertificate, Is.EqualTo(firstCertificate),
                "the restarted server uses its existing application certificate");
        }

        /// <summary>
        /// 9.1-Err-001: the application certificate has expired. The server
        /// still starts (the expiry is a suppressible validation error of its
        /// own certificate), serves the None endpoint and advertises the
        /// expired certificate, so clients can detect and report it.
        /// </summary>
        [Test]
        [Property("Compliance", "Startup and Initialization | 9.1-Err-001")]
        public async Task ServerStartsWithExpiredCertificateAndAdvertisesItAsync()
        {
            string pki = Path.Combine(m_root, "server");
            ServerFixture<ReferenceServer> server = CreateServerFixture(autoAccept: true);
            await server.LoadConfigurationAsync(pki).ConfigureAwait(false);
            CertificateIdentifier rsa = server.Config.SecurityConfiguration.ApplicationCertificates.ToArray()!
                .First(c => c.CertificateType == ObjectTypeIds.RsaSha256ApplicationCertificateType);
            string thumbprint;
            using (Certificate expired = DefaultCertificateFactory.Instance
                .CreateApplicationCertificate(
                    server.Config.ApplicationUri!,
                    server.Config.ApplicationName!,
                    rsa.SubjectName!,
                    [Utils.GetHostName(), "localhost"])
                .SetNotBefore(DateTime.UtcNow.AddYears(-2))
                .SetNotAfter(DateTime.UtcNow.AddDays(-7))
                .CreateForRSA())
            {
                thumbprint = expired.Thumbprint;
                (await expired.AddToStoreAsync(rsa.StoreType!, rsa.StorePath!, null, m_telemetry)
                    .ConfigureAwait(false)).Dispose();
            }
            m_cleanup.Add(() => server.StopAsync());
            await server.StartAsync(pki).ConfigureAwait(false);

            ClientFixture client = await CreateClientAsync().ConfigureAwait(false);
            ArrayOf<EndpointDescription> endpoints = await client
                .GetEndpointsAsync(new Uri(server.Config.ServerConfiguration!.BaseAddresses[0]))
                .ConfigureAwait(false);
            EndpointDescription secure = endpoints.ToArray()!.First(e =>
                e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256);
            using (Certificate advertised = Certificate.FromRawData(secure.ServerCertificate.ToArray()))
            {
                Assert.That(advertised.Thumbprint, Is.EqualTo(thumbprint),
                    "the server keeps and advertises its configured (expired) certificate");
                Assert.That(advertised.NotAfter, Is.LessThan(DateTime.UtcNow));
            }
            Client.ISession session = await ConnectAsync(server, SecurityPolicies.None).ConfigureAwait(false);
            DataValue state = await session.ReadValueAsync(VariableIds.Server_ServerStatus_State).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(state.StatusCode), Is.True);
        }

        /// <summary>
        /// 9.1-Err-003: the server has no certificate (first start, and again
        /// after its certificate files were deleted). It creates a new
        /// self-signed application certificate and starts.
        /// </summary>
        [Test]
        [Property("Compliance", "Startup and Initialization | 9.1-Err-003")]
        public async Task ServerCreatesMissingCertificateAndStartsAsync()
        {
            ServerFixture<ReferenceServer> first = await StartServerAsync("server").ConfigureAwait(false);
            string ownStore = first.Config.SecurityConfiguration.ApplicationCertificates[0].StorePath!;
            string ownCerts = Path.Combine(ownStore, "certs");
            string[] created = Directory.GetFiles(ownCerts);
            Assert.That(created, Is.Not.Empty, "the server created its application certificate");
            await StopAsync(first).ConfigureAwait(false);

            Directory.Delete(ownStore, true);
            ServerFixture<ReferenceServer> second = await StartServerAsync("server").ConfigureAwait(false);
            string[] recreated = Directory.GetFiles(ownCerts);
            Assert.That(recreated, Is.Not.Empty, "the server created a new certificate");

            Client.ISession session = await ConnectSecureAsync(await CreateClientAsync().ConfigureAwait(false), second)
                .ConfigureAwait(false);
            using Certificate advertised = Certificate.FromRawData(
                session.ConfiguredEndpoint.Description.ServerCertificate.ToArray());
            Assert.That(advertised.NotAfter, Is.GreaterThan(DateTime.UtcNow));
        }

        /// <summary>
        /// 9.1-Err-007: the configuration file was deleted or moved. Loading
        /// it fails with BadConfigurationError instead of starting the server
        /// with an empty or partial configuration.
        /// </summary>
        [Test]
        [Property("Compliance", "Startup and Initialization | 9.1-Err-007")]
        public async Task MissingConfigurationFileIsReportedAsync()
        {
            string missing = Path.Combine(m_root, "Missing.ReferenceServer.Config.xml");
            var application = new ApplicationInstance(m_telemetry)
            {
                ApplicationName = nameof(ReferenceServer),
                ApplicationType = ApplicationType.Server
            };
            await using (application.ConfigureAwait(false))
            {
                ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await application.LoadApplicationConfigurationAsync(missing, true)
                        .ConfigureAwait(false));
                Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
                Assert.That(application.ApplicationConfiguration, Is.Null);
            }
        }

        private ServerFixture<ReferenceServer> CreateServerFixture(bool autoAccept)
        {
            return new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AutoAccept = autoAccept,
                SecurityNone = true
            };
        }

        private async Task<ServerFixture<ReferenceServer>> StartServerAsync(
            string name,
            Action<ApplicationConfiguration>? configure = null,
            bool autoAccept = true)
        {
            string pki = Path.Combine(m_root, name);
            ServerFixture<ReferenceServer> server = CreateServerFixture(autoAccept);
            await server.LoadConfigurationAsync(pki).ConfigureAwait(false);
            configure?.Invoke(server.Config);
            m_cleanup.Add(() => server.StopAsync());
            await server.StartAsync(pki).ConfigureAwait(false);
            return server;
        }

        private static async Task StopAsync(ServerFixture<ReferenceServer> server)
        {
            await server.StopAsync().ConfigureAwait(false);
        }

        private async Task<ClientFixture> CreateClientAsync()
        {
            var client = new ClientFixture(m_telemetry);
            m_cleanup.Add(async () => await client.DisposeAsync().ConfigureAwait(false));
            await client.LoadClientConfigurationAsync(Path.Combine(m_root, "client")).ConfigureAwait(false);
            return client;
        }

        private async Task<Client.ISession> ConnectAsync(ServerFixture<ReferenceServer> server, string policy)
        {
            ClientFixture client = await CreateClientAsync().ConfigureAwait(false);
            var url = new Uri($"opc.tcp://localhost:{server.Port}/{nameof(ReferenceServer)}");
            Client.ISession session = await client.ConnectAsync(url, policy).ConfigureAwait(false);
            m_cleanup.Add(() => CloseAsync(session));
            return session;
        }

        private async Task<Client.ISession> ConnectSecureAsync(ClientFixture client, ServerFixture<ReferenceServer> server)
        {
            var url = new Uri($"opc.tcp://localhost:{server.Port}/{nameof(ReferenceServer)}");
            ConfiguredEndpoint endpoint = await client.GetEndpointAsync(url, SecurityPolicies.Basic256Sha256)
                .ConfigureAwait(false);
            Client.ISession session = await client.ConnectAsync(endpoint).ConfigureAwait(false);
            m_cleanup.Add(() => CloseAsync(session));
            return session;
        }

        private static async Task AssertSecureConnectFailsAsync(
            ClientFixture client,
            ServerFixture<ReferenceServer> server)
        {
            var url = new Uri($"opc.tcp://localhost:{server.Port}/{nameof(ReferenceServer)}");
            ConfiguredEndpoint endpoint = await client.GetEndpointAsync(url, SecurityPolicies.Basic256Sha256)
                .ConfigureAwait(false);
            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await client.ConnectAsync(endpoint).ConfigureAwait(false),
                "an untrusted client certificate is rejected");
        }

        private static async Task CloseAsync(Client.ISession session)
        {
            try
            {
                if (session.Connected)
                {
                    await session.CloseAsync().ConfigureAwait(false);
                }
            }
            catch (ServiceResultException)
            {
                // The server may be gone already.
            }
            session.Dispose();
        }

        private static List<Certificate> LoadOwnCertificates(ApplicationConfiguration configuration)
        {
            string storePath = configuration.SecurityConfiguration.ApplicationCertificates[0].StorePath!;
            return Directory.GetFiles(Path.Combine(storePath, "certs"), "*.der")
                .Select(file => Certificate.FromRawData(File.ReadAllBytes(file)))
                .ToList();
        }

        private static string Authority(string? url)
        {
            var uri = new Uri(url!);
            return uri.Scheme + "://" + uri.Port.ToString(CultureInfo.InvariantCulture);
        }

        private static int GetUnusedPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
