// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Lds.Server;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Lds.Tests
{
    /// <summary>
    /// Base fixture for in-process Local Discovery Server (LDS) conformance tests.
    /// Starts an <see cref="LdsServer"/> on an ephemeral port. Unlike
    /// <see cref="TestFixture"/>, it does NOT open a UA Session because the
    /// LDS only implements the discovery service set; tests must create a
    /// <see cref="DiscoveryClient"/> or <see cref="RegistrationClient"/> via
    /// the supplied helpers.
    /// </summary>
    /// <remarks>
    /// Multicast (LDS-ME) is OFF by default. Tests that need the network
    /// surface should derive from <see cref="LdsMeTestFixture"/>, which enables
    /// loopback-only mDNS announcement.
    /// </remarks>
    public abstract class LdsTestFixture
    {
        public ServerFixture<LdsServer> ServerFixture { get; private set; }
        public ClientFixture ClientFixture { get; private set; }
        public Uri ServerUrl { get; private set; }
        public LdsServer Lds { get; private set; }
        public ITelemetryContext Telemetry { get; }

        protected virtual bool EnableMulticast => false;

        protected LdsTestFixture()
        {
            Telemetry = NUnitTelemetryContext.Create();
            m_logger = Telemetry.CreateLogger<LdsTestFixture>();
        }

        [OneTimeSetUp]
        public async Task LdsOneTimeSetUpAsync()
        {
            m_pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();
            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.LogInformation("LDS PkiRoot: {PkiRoot}", m_pkiRoot);
            }

            ServerFixture = new ServerFixture<LdsServer>(t =>
            {
                var server = new LdsServer(t);
                if (EnableMulticast)
                {
                    server.MulticastFactory = lds => new MulticastDiscovery(
                        lds.Store,
                        loopbackOnly: true,
                        logger: t.CreateLogger<MulticastDiscovery>());
                }
                return server;
            })
            {
                AutoAccept = true,
                SecurityNone = true,
                AllNodeManagers = false,
                OperationLimits = false
            };

            await ServerFixture.LoadConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            Lds = await ServerFixture.StartAsync().ConfigureAwait(false);

            ServerUrl = new Uri(
                Utils.UriSchemeOpcTcp +
                "://localhost:" +
                ServerFixture.Port.ToString(CultureInfo.InvariantCulture));

            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.LogInformation("LDS started at {Url}", ServerUrl);
            }

            ClientFixture = new ClientFixture(telemetry: Telemetry);
            await ClientFixture.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task LdsOneTimeTearDownAsync()
        {
            if (ServerFixture != null)
            {
                try
                {
                    await ServerFixture.StopAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.LogError(ex, "Error stopping LDS.");
                }
            }

            ClientFixture?.Dispose();

            try
            {
                if (!string.IsNullOrEmpty(m_pkiRoot) && Directory.Exists(m_pkiRoot))
                {
                    Directory.Delete(m_pkiRoot, true);
                }
            }
            catch
            {
                // best-effort cleanup
            }
        }

        [SetUp]
        public void ResetLdsStore()
        {
            Lds?.Store.Clear();
        }

        protected Task<DiscoveryClient> CreateDiscoveryClientAsync(CancellationToken ct = default)
        {
            var endpointConfiguration = EndpointConfiguration.Create(ClientFixture.Config);
            return DiscoveryClient.CreateAsync(
                ServerUrl,
                endpointConfiguration,
                Telemetry,
                ct: ct);
        }

        protected Task<RegistrationClient> CreateRegistrationClientAsync(
            string securityPolicy = SecurityPolicies.Basic256Sha256,
            MessageSecurityMode securityMode = MessageSecurityMode.Sign,
            CancellationToken ct = default)
        {
            return CreateRegistrationClientAsync(
                ClientFixture.Config, ServerUrl, Telemetry, securityPolicy, securityMode, ct);
        }

        /// <summary>
        /// Creates a registration client with the application certificate of the configuration.
        /// </summary>
        internal static async Task<RegistrationClient> CreateRegistrationClientAsync(
            ApplicationConfiguration clientConfiguration,
            Uri serverUrl,
            ITelemetryContext telemetry,
            string securityPolicy = SecurityPolicies.Basic256Sha256,
            MessageSecurityMode securityMode = MessageSecurityMode.Sign,
            CancellationToken ct = default)
        {
            using DiscoveryClient discovery = await DiscoveryClient.CreateAsync(
                serverUrl,
                EndpointConfiguration.Create(clientConfiguration),
                telemetry,
                ct: ct).ConfigureAwait(false);
            ArrayOf<EndpointDescription> endpoints = await discovery
                .GetEndpointsAsync(default, ct)
                .ConfigureAwait(false);

            EndpointDescription? matching = null;
            foreach (EndpointDescription e in endpoints)
            {
                if (string.Equals(e.SecurityPolicyUri, securityPolicy, StringComparison.Ordinal) &&
                    e.SecurityMode == securityMode)
                {
                    matching = e;
                    break;
                }
            }

            if (matching == null)
            {
                throw new InvalidOperationException(
                    $"LDS does not expose endpoint with policy={securityPolicy} mode={securityMode}.");
            }

            var endpointConfiguration = EndpointConfiguration.Create(clientConfiguration);

            using CertificateEntry? instanceEntry = clientConfiguration.CertificateManager?
                .AcquireApplicationCertificateBySecurityPolicy(matching.SecurityPolicyUri ?? SecurityPolicies.None);
            Certificate instanceCertificate = (instanceEntry?.Certificate?.AddRef())!;

            return await RegistrationClient
                .CreateAsync(
                    clientConfiguration,
                    matching,
                    endpointConfiguration,
                    instanceCertificate!,
                    ct: ct)
                .ConfigureAwait(false);
        }

        private string m_pkiRoot;
        private readonly ILogger m_logger;
    }

    public abstract class LdsMeTestFixture : LdsTestFixture
    {
        protected override bool EnableMulticast => true;
    }
}
