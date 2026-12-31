// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Configuration;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;
using ClientSession = Opc.Ua.Client.ISession;
using DefaultSessionFactory = Opc.Ua.Client.DefaultSessionFactory;

namespace Opc.Ua.Redundancy.Server.Tests.Compliance
{
    /// <summary>
    /// A RedundantServerSet of in-process reference servers (OPC 10000-4 §6.6.2). Each member has its own
    /// ApplicationUri, certificate and port. Server.ServerRedundancy is published by the library's
    /// <see cref="ServerRedundancyStartupTask"/>, Server.ServiceLevel by a <see cref="LeaderServiceLevelProvider"/>
    /// with a fixed role, and FindServers returns the set through <see cref="ConfiguredRedundantServerSetProvider"/>.
    /// </summary>
    internal sealed class RedundantServerSet : IAsyncDisposable
    {
        private RedundantServerSet(RedundancySupport mode, string root)
        {
            Mode = mode;
            m_root = root;
            m_client = new ApplicationInstance(m_telemetry)
            {
                ApplicationName = "RedundancyComplianceClient",
                ApplicationType = ApplicationType.Client
            };
        }

        /// <summary>
        /// The configured redundancy mode of the set.
        /// </summary>
        public RedundancySupport Mode { get; }

        /// <summary>
        /// The members; index 0 is the active (leader) Server.
        /// </summary>
        public IReadOnlyList<RedundantSetMember> Members => m_members;

        /// <summary>
        /// The active Server.
        /// </summary>
        public RedundantSetMember Primary => m_members[0];

        /// <summary>
        /// The first backup Server.
        /// </summary>
        public RedundantSetMember Backup => m_members[1];

        /// <summary>
        /// The ApplicationUris of all members.
        /// </summary>
        public string[] ServerUris => [.. m_members.Select(member => member.ApplicationUri)];

        /// <summary>
        /// Creates the set and, unless <paramref name="startBackups"/> is false, starts all members.
        /// </summary>
        public static async Task<RedundantServerSet> StartAsync(
            RedundancySupport mode,
            CancellationToken ct,
            int count = 2,
            bool startBackups = true)
        {
            string root = Path.Combine(
                Path.GetTempPath(), "redundancy-compliance-" + Guid.NewGuid().ToString("N"));
            var set = new RedundantServerSet(mode, root);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    set.m_members.Add(new RedundantSetMember(set, i, root));
                }
                await set.InitializeClientAsync().ConfigureAwait(false);
                for (int i = 0; i < count; i++)
                {
                    if (i == 0 || startBackups)
                    {
                        await set.m_members[i].StartAsync().ConfigureAwait(false);
                    }
                }
                await set.ApplyRedundancyAsync(ct).ConfigureAwait(false);
                return set;
            }
            catch
            {
                await set.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Starts a member that was not started with the set (a Cold backup) and republishes the set.
        /// </summary>
        public async Task StartMemberAsync(RedundantSetMember member, CancellationToken ct)
        {
            await member.StartAsync().ConfigureAwait(false);
            await ApplyRedundancyAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Opens a secured (Basic256Sha256, SignAndEncrypt) UA-TCP session to a member.
        /// </summary>
        public Task<ClientSession> ConnectAsync(
            RedundantSetMember member,
            CancellationToken ct,
            IUserIdentity? identity = null)
        {
            ApplicationConfiguration configuration = m_configuration
                ?? throw new InvalidOperationException("The client is not initialized.");
            EndpointDescription endpoint = member.Fixture.Server.GetEndpoints().Find(e =>
                e.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256 &&
                e.TransportProfileUri == Profiles.UaTcpTransport)
                ?? throw new InvalidOperationException("The member has no Basic256Sha256 UA-TCP endpoint.");
            var configured = new ConfiguredEndpoint(null, endpoint, EndpointConfiguration.Create(configuration));
            var factory = new DefaultSessionFactory(m_telemetry);
            return factory.CreateAsync(
                configuration,
                configured,
                false,
                false,
                "RedundancyCompliance",
                60000,
                identity ?? new UserIdentity(),
                [],
                ct);
        }

        /// <summary>
        /// Calls FindServers on the discovery URL of a member.
        /// </summary>
        public async Task<ArrayOf<ApplicationDescription>> FindServersAsync(
            RedundantSetMember member,
            CancellationToken ct)
        {
            var endpointConfiguration = EndpointConfiguration.Create(m_configuration
                ?? throw new InvalidOperationException("The client is not initialized."));
            endpointConfiguration.OperationTimeout = 10000;
            using DiscoveryClient client = await DiscoveryClient.CreateAsync(
                new Uri(member.DiscoveryUrl),
                endpointConfiguration,
                m_telemetry,
                ct: ct).ConfigureAwait(false);
            ArrayOf<ApplicationDescription> servers = await client.FindServersAsync(default, ct)
                .ConfigureAwait(false);
            await client.CloseAsync(ct).ConfigureAwait(false);
            return servers;
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            for (int i = m_members.Count - 1; i >= 0; i--)
            {
                await m_members[i].DisposeAsync().ConfigureAwait(false);
            }
            await m_client.DisposeAsync().ConfigureAwait(false);
            m_peerStatusProtector.Dispose();
            m_peerStatusStore.Dispose();
            try
            {
                if (Directory.Exists(m_root))
                {
                    Directory.Delete(m_root, recursive: true);
                }
            }
            catch (IOException)
            {
                // A certificate store file may still be open; the temp folder is reclaimed later.
            }
            catch (UnauthorizedAccessException)
            {
                // Same as above.
            }
        }

        internal ITelemetryContext Telemetry => m_telemetry;

        internal SharedRedundantPeerStatus CreatePeerStatus(ServerRedundancyOptions options)
        {
            return new SharedRedundantPeerStatus(
                m_peerStatusStore, m_peerStatusProtector, TimeProvider.System, options.PeerStatusKeyPrefix);
        }

        private async Task ApplyRedundancyAsync(CancellationToken ct)
        {
            foreach (RedundantSetMember member in m_members)
            {
                if (member.IsRunning)
                {
                    await member.ApplyRedundancyAsync(ct).ConfigureAwait(false);
                }
            }
        }

        private async Task InitializeClientAsync()
        {
            string pki = Path.Combine(m_root, "client");
            ArrayOf<CertificateIdentifier> certificates =
                ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                    "CN=RedundancyComplianceClient, DC=localhost",
                    CertificateStoreType.Directory,
                    pki);
            m_configuration = await m_client
                .Build(
                    "urn:localhost:redundancy-compliance:client",
                    "urn:opcfoundation.org:redundancy-compliance:client")
                .SetOperationTimeout(15000)
                .AsClient()
                .AddSecurityConfiguration(certificates, pki)
                .SetAutoAcceptUntrustedCertificates(true)
                .CreateAsync()
                .ConfigureAwait(false);
            Assert.That(
                await m_client.CheckApplicationInstanceCertificatesAsync(true).ConfigureAwait(false),
                Is.True);
        }

        private readonly ITelemetryContext m_telemetry = NUnitTelemetryContext.Create();
        private readonly List<RedundantSetMember> m_members = [];
        private readonly ApplicationInstance m_client;
        private readonly string m_root;
        private readonly InMemorySharedKeyValueStore m_peerStatusStore = new();

        private readonly AesCbcHmacRecordProtector m_peerStatusProtector =
            new(Nonce.CreateRandomNonceData(32));

        private ApplicationConfiguration? m_configuration;
    }

    /// <summary>
    /// One in-process reference server of a <see cref="RedundantServerSet"/>.
    /// </summary>
    internal sealed class RedundantSetMember : IAsyncDisposable
    {
        internal RedundantSetMember(RedundantServerSet set, int index, string root)
        {
            m_set = set;
            m_pki = Path.Combine(root, "server-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            IsLeader = index == 0;
            CurrentServerId = "replica-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ApplicationUri = Utils.ReplaceLocalhost(
                "urn:localhost:UA:RedundancyCompliance:" +
                Guid.NewGuid().ToString("N") +
                ":" +
                CurrentServerId);
            m_port = ServerFixtureUtils.GetNextFreeIPPort();
            Fixture = new ServerFixture<ReferenceServer>(context => new ReferenceServer(context))
            {
                AutoAccept = true,
                SecurityNone = true
            };
        }

        /// <summary>
        /// The test fixture hosting the server.
        /// </summary>
        public ServerFixture<ReferenceServer> Fixture { get; }

        /// <summary>
        /// The member's ApplicationUri (the ServerUri used in ServerUriArray).
        /// </summary>
        public string ApplicationUri { get; }

        /// <summary>
        /// The member's identifier within a Transparent set.
        /// </summary>
        public string CurrentServerId { get; }

        /// <summary>
        /// Whether the member is the active Server.
        /// </summary>
        public bool IsLeader { get; }

        /// <summary>
        /// Whether the member is running.
        /// </summary>
        public bool IsRunning { get; private set; }

        /// <summary>
        /// The discovery URL (fixed before the member starts).
        /// </summary>
        public string DiscoveryUrl => $"{Utils.UriSchemeOpcTcp}://localhost:{Port}/{nameof(ReferenceServer)}";

        /// <summary>
        /// The listener port.
        /// </summary>
        public int Port => IsRunning ? Fixture.Port : m_port;

        /// <summary>
        /// Stops the member (simulates a failure of the Server).
        /// </summary>
        public async Task StopAsync()
        {
            if (!IsRunning)
            {
                return;
            }
            await ReleaseRedundancyAsync().ConfigureAwait(false);
            await Fixture.StopAsync().ConfigureAwait(false);
            IsRunning = false;
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
        }

        internal async Task StartAsync()
        {
            await Fixture.LoadConfigurationAsync(m_pki).ConfigureAwait(false);
            Fixture.Config.ApplicationUri = ApplicationUri;
            Fixture.Config.ServerConfiguration!.UserTokenPolicies =
                [new(UserTokenType.Anonymous), new(UserTokenType.UserName)];
            await Fixture.StartAsync(m_pki, m_port).ConfigureAwait(false);
            IsRunning = true;
        }

        internal async Task ApplyRedundancyAsync(CancellationToken ct)
        {
            await ReleaseRedundancyAsync(releaseServiceLevel: false).ConfigureAwait(false);
            ReferenceServer server = Fixture.Server;
            var options = new ServerRedundancyOptions
            {
                Mode = m_set.Mode,
                CurrentServerId = CurrentServerId
            };
            foreach (RedundantSetMember member in m_set.Members)
            {
                options.AddRedundantPeer(member.ApplicationUri, [member.DiscoveryUrl]);
                if (member != this)
                {
                    options.TransparentPeerServerIds.Add(member.CurrentServerId);
                }
            }

            if (options.IsNonTransparentMode && m_serviceLevelTask == null)
            {
                m_serviceLevelProvider = new LeaderServiceLevelProvider(
                    new StaticLeaderElection(IsLeader), m_set.Mode);
                m_serviceLevelTask = new ServiceLevelStartupTask(m_serviceLevelProvider);
                await m_serviceLevelTask.OnServerStartedAsync(server.CurrentInstance, ct).ConfigureAwait(false);
            }

            m_controller = m_set.Mode == RedundancySupport.Transparent
                ? new ServerRedundancyController(options, m_set.CreatePeerStatus(options))
                : new ServerRedundancyController(options);
            m_redundancyTask = new ServerRedundancyStartupTask(m_controller);
            await m_redundancyTask.OnServerStartedAsync(server.CurrentInstance, ct).ConfigureAwait(false);
            server.RedundantServerSetProvider = new ConfiguredRedundantServerSetProvider(options);
        }

        private async Task ReleaseRedundancyAsync(bool releaseServiceLevel = true)
        {
            if (m_redundancyTask != null)
            {
                await m_redundancyTask.DisposeAsync().ConfigureAwait(false);
                m_redundancyTask = null;
            }
            m_controller?.Dispose();
            m_controller = null;
            if (!releaseServiceLevel)
            {
                return;
            }
            m_serviceLevelTask?.Dispose();
            m_serviceLevelTask = null;
            m_serviceLevelProvider?.Dispose();
            m_serviceLevelProvider = null;
        }

        private readonly RedundantServerSet m_set;
        private readonly string m_pki;
        private readonly int m_port;
        private ServerRedundancyController? m_controller;
        private ServerRedundancyStartupTask? m_redundancyTask;
        private LeaderServiceLevelProvider? m_serviceLevelProvider;
        private ServiceLevelStartupTask? m_serviceLevelTask;
    }
}
