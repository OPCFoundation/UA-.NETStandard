// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using NUnit.Framework;
using Opc.Ua.AI.Inference;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Server.UserDatabase;
using Opc.Ua.Server.UserManagement;
using Opc.Ua.Tests;
using IServerContext = Opc.Ua.Server.IServerContext;
using IServerInternal = Opc.Ua.Server.IServerInternal;
using Ua = Opc.Ua;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Shares a local authenticated AI server across signed integration cases.
    /// </summary>
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// Proves both ordinary users can reach the same configured AI host without dispatching inference.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task SignedAiFixtureOpensDistinctAuthenticatedSessionsAsync()
        {
            return WithOwnedAiSessionsAsync(async (owner, other, _, _, ct) =>
            {
                Assert.That(owner.SessionId, Is.Not.EqualTo(other.SessionId));
                NodeId ownerRoot = await BrowseAiRootAsync(owner, ct).ConfigureAwait(false);
                NodeId otherRoot = await BrowseAiRootAsync(other, ct).ConfigureAwait(false);
                Assert.That(otherRoot, Is.EqualTo(ownerRoot));
            });
        }

        private static Task WithReadOnlyAiSessionAsync(Func<ISession, CancellationToken, Task> inspect)
        {
            return RunSignedAiFixtureAsync((session, _, _, ct) => inspect(session, ct));
        }

        private static Task WithOwnedAiSessionsAsync(
            Func<ISession, ISession, IServerContext, ITelemetryContext, CancellationToken, Task> inspect,
            Action<IServiceCollection>? configureServices = null,
            string ownerName = k_readOnlyFixtureOwner,
            string? configurationFailure = null)
        {
            return RunSignedAiFixtureAsync(static (_, _, _, _) => Task.CompletedTask,
                inspect, configureServices, ownerName, configurationFailure);
        }

        private static async Task RunSignedAiFixtureAsync(
            Func<ISession, IServerContext, ITelemetryContext, CancellationToken, Task> inspect,
            Func<ISession, ISession, IServerContext, ITelemetryContext, CancellationToken, Task>? inspectPair = null,
            Action<IServiceCollection>? configureServices = null,
            string ownerName = k_readOnlyFixtureOwner,
            string? configurationFailure = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            DirectoryInfo root = Directory.CreateTempSubdirectory("opcua-ai-signed-");
            try
            {
                await WithHostedAiServerAsync(root.FullName, ownerName, configureServices, inspect, inspectPair,
                    configurationFailure, timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        private static async Task WithHostedAiServerAsync(
            string root,
            string ownerName,
            Action<IServiceCollection>? configureServices,
            Func<ISession, IServerContext, ITelemetryContext, CancellationToken, Task> inspect,
            Func<ISession, ISession, IServerContext, ITelemetryContext, CancellationToken, Task>? inspectPair,
            string? configurationFailure,
            CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            string clientRoot = Path.Combine(root, "client");
            string serverRoot = Path.Combine(root, "server");
            const string clientName = "Physical AI Signed Fixture Client";
            var application = new ApplicationInstance(telemetry)
            {
                ApplicationType = ApplicationType.Client,
                ApplicationName = clientName
            };
            ApplicationConfiguration configuration = await application
                .Build("urn:localhost:physical-ai-fixture-client", "urn:physical-ai-fixture")
                .AsClient()
                .AddSecurityConfiguration(
                    ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                        "CN=" + clientName, CertificateStoreType.Directory, clientRoot),
                    clientRoot)
                .SetAutoAcceptUntrustedCertificates(false)
                .CreateAsync(ct).ConfigureAwait(false);
            await application.CheckApplicationInstanceCertificatesAsync(false, ct: ct).ConfigureAwait(false);
            await TrustFixturePeersAsync(clientRoot, serverRoot, telemetry, ct).ConfigureAwait(false);

            var users = new LinqUserDatabase();
            byte[] ownerPassword = CreateFixturePassword(users, ownerName);
            byte[]? otherPassword = inspectPair is null ? null : CreateFixturePassword(users, k_readOnlyFixtureOther);
            var backend = new Mock<IInferenceBackend>(MockBehavior.Strict);
            backend.SetupGet(provider => provider.Site).Returns(InferenceSite.OnServer);
            var ready = new SignedFixtureServerReady();
            string endpointUrl = GetLoopbackEndpoint();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IServerStartupTask>(ready);
            services.AddSingleton<IUserDatabase>(users);
            services.AddSingleton<IUserManagement, UserManagement>();
            services.AddSingleton(new InferenceBackends(backend.Object));
            services.AddOpcUa()
                .AddServer(options =>
                {
                    options.ApplicationName = "Physical AI Signed Fixture Server";
                    options.ApplicationUri = "urn:localhost:physical-ai-fixture-server";
                    options.ProductUri = "urn:physical-ai-fixture";
                    options.PkiRoot = serverRoot;
                    options.AutoAcceptUntrustedCertificates = false;
                    options.IncludeSignAndEncryptPolicies = true;
                    options.IncludeUnsecurePolicyNone = false;
                    options.EndpointUrls.Add(endpointUrl);
                    options.UserTokenPolicies.Add(new OpcUaUserTokenPolicy { TokenType = UserTokenType.UserName });
                })
                .AddDefaultIdentityAuthenticators(options => options.EnableUserNamePassword = true)
                .AddAI(configure: options =>
                {
                    options.EnableCatalogue = false;
                    options.EnableLearningLoop = false;
                    options.EnableFallback = false;
                }, configureBackend: options =>
                {
                    options.Site = InferenceSite.OnServer;
                    options.Models.Add(new BackendModel { Publisher = "test", Name = "configured", Version = "1" });
                });
            configureServices?.Invoke(services);

            await using ServiceProvider provider = services.BuildServiceProvider();
            var hosted = (BackgroundService)provider.GetRequiredService<IHostedService>();
            try
            {
                if (configurationFailure is not null)
                {
                    await Assert.ThatAsync(StartAsync,
                        Throws.TypeOf<ServiceResultException>()
                            .With.Property(nameof(ServiceResultException.StatusCode))
                                .EqualTo(StatusCodes.BadConfigurationError)
                            .And.Property(nameof(Exception.InnerException)).Property(nameof(Exception.Message))
                                .Contains(configurationFailure)).ConfigureAwait(false);
                    Assert.That(ready.Ready.IsCompleted, Is.False);
                    Assert.That(backend.Invocations.All(invocation => invocation.Method.Name == "get_Site"), Is.True);
                    return;
                }
                await StartAsync().ConfigureAwait(false);
                IServerContext server = await ready.Ready.ConfigureAwait(false);
                await TrustFixturePeersAsync(serverRoot, clientRoot, telemetry, ct).ConfigureAwait(false);

                EndpointDescription? description = await CoreClientUtils
                    .SelectEndpointAsync(configuration, endpointUrl, true, telemetry, ct).ConfigureAwait(false);
                Assert.That(description, Is.Not.Null);
                Assert.That(description!.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                var endpoint = new ConfiguredEndpoint(null, description, EndpointConfiguration.Create(configuration));
                var sessions = new DefaultSessionFactory(telemetry);
                await using ISession owner = await OpenAsync(ownerName, ownerPassword).ConfigureAwait(false);
                await inspect(owner, server, telemetry, ct).ConfigureAwait(false);
                if (inspectPair is not null && otherPassword is not null)
                {
                    await using ISession other = await OpenAsync(k_readOnlyFixtureOther, otherPassword)
                        .ConfigureAwait(false);
                    await inspectPair(owner, other, server, telemetry, ct).ConfigureAwait(false);
                }

                Assert.That(backend.Invocations.All(invocation => invocation.Method.Name == "get_Site"), Is.True);
                TestContext.Out.WriteLine("Read-only AI fixture: providerOperations=0");

                async Task StartAsync()
                {
                    await hosted.StartAsync(ct).ConfigureAwait(false);
                    Task started = await Task.WhenAny(ready.Ready, hosted.ExecuteTask!).WaitAsync(ct)
                        .ConfigureAwait(false);
                    await started.ConfigureAwait(false);
                    Assert.That(started, Is.SameAs(ready.Ready),
                        "Server stopped before the fixture reached readiness.");
                }

                async Task<ISession> OpenAsync(string userName, byte[] password)
                {
                    ISession session = await sessions.CreateAsync(configuration, endpoint, false,
                        userName, 60000, new UserIdentity(userName, password.AsSpan()), default, ct)
                        .ConfigureAwait(false);
                    try
                    {
                        Assert.That(session.ConfiguredEndpoint.Description.SecurityMode,
                            Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                        Assert.That(session.Identity.TokenType, Is.EqualTo(UserTokenType.UserName));
                        Assert.That(session.Identity.DisplayName, Is.EqualTo(userName));
                        var accepted = ((IServerInternal)server).SessionManager.GetSessions()
                            .Single(candidate => candidate.Id == session.SessionId);
                        var roles = accepted.EffectiveIdentity.GrantedRoleIds.ToList();
                        Assert.That(roles, Does.Contain(Ua.ObjectIds.WellKnownRole_AuthenticatedUser));
                        Assert.That(roles.All(role => role == Ua.ObjectIds.WellKnownRole_AuthenticatedUser ||
                            role == Ua.ObjectIds.WellKnownRole_Anonymous ||
                            role == Ua.ObjectIds.WellKnownRole_TrustedApplication), Is.True,
                            $"Unexpected fixture role: {string.Join(", ", roles)}.");
                        TestContext.Out.WriteLine(
                            $"Signed AI fixture: {endpointUrl}; SignAndEncrypt; UserName; " +
                            $"{userName}; {session.SessionId}; roles={string.Join(",", roles)}");
                        return session;
                    }
                    catch
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(ownerPassword);
                if (otherPassword is not null)
                {
                    CryptographicOperations.ZeroMemory(otherPassword);
                }
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await hosted.StopAsync(stop.Token).ConfigureAwait(false);
            }
        }

        private static byte[] CreateFixturePassword(LinqUserDatabase users, string userName)
        {
            byte[] password = Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
            Assert.That(users.CreateUser(userName, password, [Ua.Server.Role.AuthenticatedUser], default,
                string.Empty), Is.True);
            return password;
        }

        private static async Task TrustFixturePeersAsync(
            string sourceRoot, string destinationRoot, ITelemetryContext telemetry, CancellationToken ct)
        {
            using var own = new DirectoryCertificateStore(telemetry);
            own.Open(sourceRoot, noPrivateKeys: true);
            using var trusted = new DirectoryCertificateStore(telemetry);
            trusted.Open(Path.Combine(destinationRoot, "trusted"), noPrivateKeys: true);
            using CertificateCollection certificates = await own.EnumerateAsync(ct).ConfigureAwait(false);
            Assert.That(certificates, Is.Not.Empty);
            foreach (Certificate certificate in certificates)
            {
                await trusted.AddAsync(certificate, ct: ct).ConfigureAwait(false);
            }
        }

        private static string GetLoopbackEndpoint()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return $"opc.tcp://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/PhysicalAiFixture";
        }

        private static async Task<NodeId> BrowseAiRootAsync(ISession session, CancellationToken ct)
        {
            ReadResponse namespaces = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = Ua.VariableIds.Server_NamespaceArray, AttributeId = Attributes.Value }],
                ct).ConfigureAwait(false);
            DataValue value = namespaces.Results.ToList().Single();
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<string> uris), Is.True);
            int ns = uris.ToList().IndexOf("http://opcfoundation.org/UA/AI/");
            Assert.That(ns, Is.InRange(1, ushort.MaxValue));

            BrowseResponse browsed = await session.BrowseAsync(null, null, 0,
                [new BrowseDescription
                {
                    NodeId = Ua.ObjectIds.Server,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent,
                    NodeClassMask = (uint)NodeClass.Object,
                    ResultMask = (uint)BrowseResultMask.All
                }], ct).ConfigureAwait(false);
            BrowseResult response = browsed.Results.ToList().Single();
            Assert.That(response.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.ContinuationPoint.IsEmpty, Is.True);
            var name = new QualifiedName("AiModelManagement", (ushort)ns);
            ReferenceDescription root = response.References.ToList().Single(reference => reference.BrowseName == name);
            NodeId id = ExpandedNodeId.ToNodeId(root.NodeId, session.NamespaceUris);
            Assert.That(id.IsNull, Is.False);
            return id;
        }

        private sealed class SignedFixtureServerReady : IServerStartupTask
        {
            public Task<IServerContext> Ready => m_ready.Task;

            public ValueTask OnServerStartedAsync(IServerContext server, CancellationToken cancellationToken = default)
            {
                m_ready.SetResult(server);
                return ValueTask.CompletedTask;
            }

            private readonly TaskCompletionSource<IServerContext> m_ready =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private const string k_readOnlyFixtureOwner = "root-reader";
        private const string k_readOnlyFixtureOther = "other-reader";
    }
}
