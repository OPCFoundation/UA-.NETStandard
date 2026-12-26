// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Opc.Ua.WotCon.Client;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.WotCon.Tests
{
    /// <summary>
    /// Verifies the Server TD exporter against explicitly trusted local Server applications.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    [Category("Integration")]
    // CA1001: NUnit owns this fixture and TearDownAsync disposes m_client asynchronously.
    // TODO: Replace the analyzer pragma when NUnit supports an async fixture disposal hook.
#pragma warning disable CA1001
    public sealed class WotServerThingDescriptionExporterTests
#pragma warning restore CA1001
    {
        /// <summary>
        /// Starts a private Server and establishes mutual application certificate trust.
        /// </summary>
        [SetUp]
        public async Task SetUpAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            m_pkiRoot = Path.Combine(Path.GetTempPath(), "wot-server-td-" + Guid.NewGuid().ToString("N"));
            m_client = new ClientFixture(telemetry);
            await m_client.LoadClientConfigurationAsync(Path.Combine(m_pkiRoot, "client"), "TdExporter");
            m_client.Config.SecurityConfiguration.AutoAcceptUntrustedCertificates = false;
            m_client.Config.CertificateManager!.AcceptError = static (_, _) => false;
            m_server = new ServerFixture<StandardServer>(static context => new StandardServer(context))
            {
                SecurityNone = true
            };
            await StartServerAsync(m_server, "described", telemetry);
        }

        /// <summary>
        /// Stops the owned applications and removes only their private test stores.
        /// </summary>
        [TearDown]
        public async Task TearDownAsync()
        {
            if (m_otherServer is not null)
            {
                await m_otherServer.StopAsync();
            }
            if (m_server is not null)
            {
                await m_server.StopAsync();
            }
            if (m_client is not null)
            {
                await m_client.DisposeAsync();
            }
            if (Directory.Exists(m_pkiRoot))
            {
                Directory.Delete(m_pkiRoot, recursive: true);
            }
        }

        /// <summary>
        /// The DI-registered exporter emits the described peer's identity, not its own.
        /// </summary>
        [Test]
        public async Task ExportsApplicationUriOfAuthenticatedServerNotExporterAsync()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddWotConClient();
            await using ServiceProvider serviceProvider = services.BuildServiceProvider();
            var exporter = serviceProvider.GetRequiredService<WotServerThingDescriptionExporter>();
            using JsonDocument draft = JsonDocument.Parse("""{ "title": "Server", "uav:id": "i=2253" }""");
            await using ISession session = await ConnectAsync(m_server, MessageSecurityMode.SignAndEncrypt);

            ByteString exported = await exporter.ExportAsync((ISessionBindingProvider)session, [], draft.RootElement);

            using JsonDocument document = JsonDocument.Parse(exported.ToArray());
            Assert.Multiple(() =>
            {
                Assert.That(m_server.Config.ApplicationUri, Is.EqualTo(ServerApplicationUri));
                Assert.That(m_client.Config.ApplicationUri, Is.Not.EqualTo(m_server.Config.ApplicationUri));
                Assert.That(document.RootElement.GetProperty("id").GetString(),
                    Is.EqualTo("urn:opcua:wot:server:urn%3Afixture%3AWoT%3APump"));
                Assert.That(document.RootElement.GetProperty("uav:id").GetString(), Is.EqualTo("i=2253"));
                Assert.That(draft.RootElement.TryGetProperty("id", out _), Is.False);
            });
        }

        /// <summary>
        /// Two distinct authenticated applications cannot share a generated ID.
        /// </summary>
        [Test]
        public async Task RejectsDuplicateUriFromDistinctAuthenticatedServersAsync()
        {
            m_otherServer = new ServerFixture<StandardServer>(static context => new StandardServer(context));
            await StartServerAsync(m_otherServer, "duplicate", NUnitTelemetryContext.Create());
            using JsonDocument draft = JsonDocument.Parse("""{ "title": "Server", "uav:id": "i=2253" }""");
            await using ISession selected = await ConnectAsync(m_server, MessageSecurityMode.SignAndEncrypt);
            await using ISession other = await ConnectAsync(m_otherServer, MessageSecurityMode.SignAndEncrypt);
            Assert.That(m_otherServer.Config.ApplicationUri, Is.EqualTo(m_server.Config.ApplicationUri));
            Assert.That(other.TransportChannel.ServerChannelCertificate,
                Is.Not.EqualTo(selected.TransportChannel.ServerChannelCertificate));
            Assert.That(m_otherServer.Port, Is.Not.EqualTo(m_server.Port));

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await new WotServerThingDescriptionExporter().ExportAsync(
                    (ISessionBindingProvider)selected, [(ISessionBindingProvider)other], draft.RootElement));

            Assert.Multiple(() =>
            {
                Assert.That(error?.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUriInvalid));
                Assert.That(error?.Message, Does.Contain("Distinct Server instances assert the same ApplicationUri."));
                Assert.That(draft.RootElement.TryGetProperty("id", out _), Is.False);
            });
        }

        /// <summary>
        /// A live connection without application authentication must not be used to mint an ID.
        /// </summary>
        [Test]
        public async Task RejectsUnauthenticatedServerSessionAsync()
        {
            using JsonDocument draft = JsonDocument.Parse("""{ "title": "Server" }""");
            await using ISession session = await ConnectAsync(m_server, MessageSecurityMode.None);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await new WotServerThingDescriptionExporter().ExportAsync(
                    (ISessionBindingProvider)session, [], draft.RootElement));

            Assert.Multiple(() =>
            {
                Assert.That(error?.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
                Assert.That(error?.Message, Does.Contain("certificate-authenticated UA TCP Session"));
            });
        }

        /// <summary>
        /// The live URI must match the peer certificate exactly; discovery metadata is not a fallback.
        /// </summary>
        [Test]
        public async Task RejectsAuthenticatedServerArrayClaimThatDisagreesWithCertificateAsync()
        {
            using JsonDocument draft = JsonDocument.Parse("""{ "title": "Server" }""");
            await using ISession session = await ConnectAsync(m_server, MessageSecurityMode.SignAndEncrypt);
            NodeState? node = await m_server.Server.CurrentInstance.NodeManager
                .FindNodeInAddressSpaceAsync(Ua.VariableIds.Server_ServerArray);
            Assert.That(node, Is.InstanceOf<BaseVariableState>());
            var serverArray = (BaseVariableState)node!;
            VariableValueSource original = serverArray.ValueSource;
            serverArray.ValueSource = VariableValueSource.Callback(
                static (NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    value = new Variant(s_mismatchedServerUris);
                    return ServiceResult.Good;
                });
            try
            {
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await new WotServerThingDescriptionExporter().ExportAsync(
                        (ISessionBindingProvider)session, [], draft.RootElement));

                Assert.Multiple(() =>
                {
                    Assert.That(error?.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUriInvalid));
                    Assert.That(error?.Message, Does.Contain("certificate does not uniquely identify"));
                });
            }
            finally
            {
                serverArray.ValueSource = original;
            }
        }

        private async Task StartServerAsync(
            ServerFixture<StandardServer> fixture, string directory, ITelemetryContext telemetry)
        {
            using Certificate clientCertificate = await m_client.Config.SecurityConfiguration
                .FindApplicationCertificateAsync(SecurityPolicies.Basic256Sha256, false, telemetry)
                ?? throw new InvalidOperationException("The owned exporter has no application certificate.");
            await fixture.LoadConfigurationAsync(Path.Combine(m_pkiRoot, directory));
            fixture.Config.ApplicationUri = ServerApplicationUri;
            await TrustAsync(fixture.Config, clientCertificate, telemetry);
            await fixture.StartAsync();
            using Certificate peerCertificate = await fixture.Config.SecurityConfiguration
                .FindApplicationCertificateAsync(SecurityPolicies.Basic256Sha256, false, telemetry)
                ?? throw new InvalidOperationException("The owned Server has no application certificate.");
            await TrustAsync(m_client.Config, peerCertificate, telemetry);
        }

        private Task<ISession> ConnectAsync(ServerFixture<StandardServer> fixture, MessageSecurityMode mode)
        {
            string policy = mode == MessageSecurityMode.None ? SecurityPolicies.None : SecurityPolicies.Basic256Sha256;
            EndpointDescription endpoint = fixture.Server.GetEndpoints().ToList().First(candidate =>
                candidate.SecurityMode == mode && candidate.SecurityPolicyUri == policy);
            return m_client.ConnectAsync(new ConfiguredEndpoint(
                null, endpoint, EndpointConfiguration.Create(m_client.Config)));
        }

        private static async Task TrustAsync(
            ApplicationConfiguration configuration, Certificate certificate, ITelemetryContext telemetry)
        {
            using var publicCertificate = Certificate.FromRawData(certificate.RawData);
            using ICertificateStore store = configuration.SecurityConfiguration.TrustedPeerCertificates
                .OpenStore(telemetry) ?? throw new InvalidOperationException("No private fixture trust store.");
            await store.AddAsync(publicCertificate);
        }

        private const string ServerApplicationUri = "urn:fixture:WoT:Pump";
        private static readonly ArrayOf<string> s_mismatchedServerUris = ["urn:fixture:WoT:pump"];
        private string m_pkiRoot = null!;
        private ClientFixture m_client = null!;
        private ServerFixture<StandardServer> m_server = null!;
        private ServerFixture<StandardServer>? m_otherServer;
    }
}
