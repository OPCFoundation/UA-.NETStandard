// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.Client.Tests
{
    /// <summary>
    /// The discovery endpoints an endpoint was selected from are compared
    /// with the endpoints the server returns in CreateSession.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("Session")]
    [NonParallelizable]
    public sealed class SessionSelectionEndpointsTests : ClientTestFramework
    {
        public SessionSelectionEndpointsTests()
            : base(Utils.UriSchemeOpcTcp)
        {
            SingleSession = false;
        }

        [OneTimeSetUp]
        public override Task OneTimeSetUpAsync()
        {
            SingleSession = false;
            return base.OneTimeSetUpAsync();
        }

        [OneTimeTearDown]
        public override Task OneTimeTearDownAsync()
        {
            return base.OneTimeTearDownAsync();
        }

        /// <summary>
        /// An endpoint selected through discovery keeps the discovery
        /// endpoints, and they match the endpoints of CreateSession.
        /// </summary>
        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, true, false)]
        [TestCase(false, false, true)]
        [TestCase(true, false, true)]
        [TestCase(false, true, true)]
        [TestCase(true, true, true)]
        public async Task SelectedEndpointKeepsItsDiscoveryEndpointsAsync(
            bool updateBeforeConnect,
            bool clone,
            bool useGetEndpoints2)
        {
            ApplicationConfiguration config = ClientFixture.Config;
            ArrayOf<EndpointDescription> honest = await ClientFixture
                .GetEndpointsAsync(ServerUrl).ConfigureAwait(false);

            // GetEndpoints2 is the default; the update before connect uses it too,
            // also for an endpoint that was selected from a list of endpoints.
            EndpointDescription? selected = useGetEndpoints2
                ? await CoreClientUtils.SelectEndpointAsync(
                    config, ServerUrl.ToString(), useSecurity: true, Telemetry).ConfigureAwait(false)
                : await CoreClientUtils.SelectEndpointAsync(
                    config, ServerUrl.ToString(), useSecurity: true, CoreClientUtils.DefaultDiscoverTimeout,
                    useGetEndpoints2: false, Telemetry).ConfigureAwait(false);
            Assert.That(selected, Is.Not.Null);

            // an application may copy the description before it connects.
            var configured = new ConfiguredEndpoint(
                null, clone ? CoreUtils.Clone(selected)! : selected!, EndpointConfiguration.Create(config));
            if (useGetEndpoints2)
            {
                // the configuration of the server is kept, not a list of its endpoints.
                Assert.That(configured.DiscoveryEndpoints.IsEmpty, Is.True);
                Assert.That(configured.DiscoveryConfiguration, Is.Not.Null);
                Assert.That(configured.DiscoverySecurityPolicyUris.IsEmpty, Is.False);
            }
            else
            {
                Assert.That(configured.DiscoveryConfiguration, Is.Null);
                Assert.That(configured.DiscoveryEndpoints.Count, Is.EqualTo(honest.Count));
            }

            ISession session = await new DefaultSessionFactory(Telemetry).CreateAsync(
                config, configured, updateBeforeConnect, false, "selection-endpoints",
                60000, new UserIdentity(), default).ConfigureAwait(false);
            try
            {
                Assert.That(session.Connected, Is.True);
                Assert.That(session.Endpoint.SecurityMode, Is.EqualTo(selected!.SecurityMode));
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
                session.Dispose();
            }
        }

        /// <summary>
        /// When the endpoints the selection was made from differ from the
        /// endpoints of the server, the session is not created: either the
        /// discovery update before connect or CreateSession reports
        /// BadSecurityChecksFailed.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task EndpointsThatDifferFromTheSelectionAreRefusedAsync(bool updateBeforeConnect, bool clone)
        {
            ApplicationConfiguration config = ClientFixture.Config;
            ArrayOf<EndpointDescription> honest = await ClientFixture
                .GetEndpointsAsync(ServerUrl).ConfigureAwait(false);

            // a discovery reply without the SignAndEncrypt endpoints.
            ArrayOf<EndpointDescription> partial = honest.ToArray()!
                .Where(e => e.SecurityMode != MessageSecurityMode.SignAndEncrypt)
                .Select(e => CoreUtils.Clone(e)!)
                .ToArray();
            EndpointDescription? selected = CoreClientUtils.SelectEndpoint(
                config, ServerUrl, partial, useSecurity: true, Telemetry);
            Assert.That(selected, Is.Not.Null);
            Assert.That(selected!.SecurityMode, Is.EqualTo(MessageSecurityMode.Sign));

            // what SelectEndpointAsync records when discovery returned that reply.
            MethodInfo setSelection = typeof(ConfiguredEndpoint).GetMethod(
                "SetSelectionEndpoints",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.That(setSelection, Is.Not.Null);
            setSelection.Invoke(null, [selected, partial]);

            var configured = new ConfiguredEndpoint(
                null, clone ? CoreUtils.Clone(selected)! : selected, EndpointConfiguration.Create(config));

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                ISession session = await new DefaultSessionFactory(Telemetry).CreateAsync(
                    config, configured, updateBeforeConnect, false, "selection-mismatch",
                    60000, new UserIdentity(), default).ConfigureAwait(false);
                session.Dispose();
            }))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        /// <summary>
        /// The same for the configuration returned by GetEndpoints2: a reply
        /// without the SignAndEncrypt mode selects a Sign endpoint, and the
        /// session is not created because CreateSession returns the mode.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ConfigurationThatDiffersFromTheServerIsRefusedAsync(bool updateBeforeConnect)
        {
            ApplicationConfiguration config = ClientFixture.Config;
            ArrayOf<string> supported = [SecurityPolicies.None, SecurityPolicies.Basic256Sha256];
            ServerEndpointConfiguration partial = await GetConfigurationAsync(supported).ConfigureAwait(false);
            foreach (EndpointSecurityConfiguration security in partial.SecurityConfigurations)
            {
                security.SecurityModes = security.SecurityModes.ToArray()!
                    .Where(mode => mode != MessageSecurityMode.SignAndEncrypt)
                    .ToArray();
            }

            EndpointDescription? selected = CoreClientUtils.SelectEndpoint(
                config, ServerUrl, partial, useSecurity: true, Telemetry);
            Assert.That(selected, Is.Not.Null);
            Assert.That(selected!.SecurityMode, Is.EqualTo(MessageSecurityMode.Sign));
            SetSelectionConfiguration(selected, partial, supported);

            var configured = new ConfiguredEndpoint(null, selected, EndpointConfiguration.Create(config));

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                ISession session = await new DefaultSessionFactory(Telemetry).CreateAsync(
                    config, configured, updateBeforeConnect, false, "configuration-mismatch",
                    60000, new UserIdentity(), default).ConfigureAwait(false);
                session.Dispose();
            }))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        /// <summary>
        /// GetEndpoints2 is asked for the SecurityPolicies the client supports,
        /// and CreateSession returns the endpoints of every SecurityPolicy of
        /// the server. The endpoints of the other SecurityPolicies are not
        /// missing from discovery: the same filter applies to both before they
        /// are compared. Without the filter the session is refused, which shows
        /// that the server has more SecurityPolicies than the client asked for.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task EndpointsOfSecurityPoliciesThatWereNotRequestedAreNotComparedAsync(bool filtered)
        {
            ApplicationConfiguration config = ClientFixture.Config;
            ArrayOf<string> requested = [SecurityPolicies.None, SecurityPolicies.Basic256Sha256];
            ServerEndpointConfiguration configuration = await GetConfigurationAsync(requested)
                .ConfigureAwait(false);
            Assert.That(
                configuration.SecurityConfigurations.ToArray()!.All(
                    security => requested.ToArray()!.Contains(security.SecurityPolicyUri)),
                Is.True);

            EndpointDescription? selected = CoreClientUtils.SelectEndpoint(
                config, ServerUrl, configuration, useSecurity: true, Telemetry);
            Assert.That(selected, Is.Not.Null);
            Assert.That(selected!.SecurityPolicyUri, Is.EqualTo(SecurityPolicies.Basic256Sha256));
            SetSelectionConfiguration(selected, configuration, filtered ? requested : default);

            var configured = new ConfiguredEndpoint(null, selected, EndpointConfiguration.Create(config));

            if (!filtered)
            {
                ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
                {
                    ISession refused = await new DefaultSessionFactory(Telemetry).CreateAsync(
                        config, configured, false, false, "not-requested-policies",
                        60000, new UserIdentity(), default).ConfigureAwait(false);
                    refused.Dispose();
                }))!;
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
                return;
            }

            ISession session = await new DefaultSessionFactory(Telemetry).CreateAsync(
                config, configured, false, false, "not-requested-policies",
                60000, new UserIdentity(), default).ConfigureAwait(false);
            try
            {
                Assert.That(session.Connected, Is.True);
                Assert.That(session.Endpoint.SecurityPolicyUri, Is.EqualTo(SecurityPolicies.Basic256Sha256));
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
                session.Dispose();
            }
        }

        private async Task<ServerEndpointConfiguration> GetConfigurationAsync(ArrayOf<string> securityPolicyUris)
        {
            ApplicationConfiguration config = ClientFixture.Config;
            using DiscoveryClient client = await DiscoveryClient.CreateAsync(
                config, ServerUrl, EndpointConfiguration.Create(config)).ConfigureAwait(false);
            ServerEndpointConfiguration configuration = await client
                .GetServerEndpointConfigurationAsync(default, securityPolicyUris).ConfigureAwait(false);
            await client.CloseAsync().ConfigureAwait(false);
            return configuration;
        }

        /// <summary>
        /// What SelectEndpointAsync records when GetEndpoints2 returned the configuration.
        /// </summary>
        private static void SetSelectionConfiguration(
            EndpointDescription selected,
            ServerEndpointConfiguration configuration,
            ArrayOf<string> securityPolicyUris)
        {
            MethodInfo setSelection = typeof(ConfiguredEndpoint).GetMethod(
                "SetSelectionConfiguration",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.That(setSelection, Is.Not.Null);
            setSelection.Invoke(null, [selected, configuration, securityPolicyUris]);
        }

        /// <summary>
        /// Only the endpoints with the transport profile of the current channel are
        /// compared (OPC 10000-4 §5.7.2.2). A server whose endpoints on another
        /// transport differ from its opc.tcp endpoints, here an https endpoint that
        /// only discovery lists, still connects over opc.tcp.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task EndpointsOfOtherTransportsAreNotComparedAsync(bool updateBeforeConnect)
        {
            ApplicationConfiguration config = ClientFixture.Config;
            ArrayOf<EndpointDescription> honest = await ClientFixture
                .GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            Assert.That(honest.ToArray()!.All(e => e!.TransportProfileUri == Profiles.UaTcpTransport), Is.True);

            // discovery also lists an https endpoint, described differently.
            EndpointDescription https = CoreUtils.Clone(honest[0])!;
            https.EndpointUrl = "https://localhost:62541/";
            https.TransportProfileUri = Profiles.HttpsBinaryTransport;
            https.SecurityLevel = 200;
            https.UserIdentityTokens = [new UserTokenPolicy(UserTokenType.Anonymous) { PolicyId = "https-anon" }];
            ArrayOf<EndpointDescription> mixed = [.. honest.ToArray()!.Select(e => CoreUtils.Clone(e)!), https];

            EndpointDescription? selected = CoreClientUtils.SelectEndpoint(
                config, ServerUrl, mixed, useSecurity: true, Telemetry);
            Assert.That(selected, Is.Not.Null);
            Assert.That(selected!.TransportProfileUri, Is.EqualTo(Profiles.UaTcpTransport));
            SetSelectionEndpoints(selected, mixed);

            var configured = new ConfiguredEndpoint(null, selected, EndpointConfiguration.Create(config));
            ISession session = await new DefaultSessionFactory(Telemetry).CreateAsync(
                config, configured, updateBeforeConnect, false, "selection-other-transport",
                60000, new UserIdentity(), default).ConfigureAwait(false);
            try
            {
                Assert.That(session.Connected, Is.True);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
                session.Dispose();
            }
        }

        /// <summary>
        /// <see cref="ClientConfiguration.VerifyServerEndpointsWithDiscovery"/> turns
        /// the comparison off: a client with configured security options ignores the
        /// list (OPC 10000-4 §5.7.2.2), also when it differs from the selection.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task EndpointComparisonCanBeTurnedOffAsync(bool updateBeforeConnect)
        {
            ApplicationConfiguration config = ClientFixture.Config;
            ArrayOf<EndpointDescription> honest = await ClientFixture
                .GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            ArrayOf<EndpointDescription> partial = honest.ToArray()!
                .Where(e => e.SecurityMode != MessageSecurityMode.SignAndEncrypt)
                .Select(e => CoreUtils.Clone(e)!)
                .ToArray();
            EndpointDescription? selected = CoreClientUtils.SelectEndpoint(
                config, ServerUrl, partial, useSecurity: true, Telemetry);
            Assert.That(selected, Is.Not.Null);
            SetSelectionEndpoints(selected!, partial);
            var configured = new ConfiguredEndpoint(null, selected!, EndpointConfiguration.Create(config));

            ClientConfiguration clientConfiguration = config.ClientConfiguration!;
            bool verify = clientConfiguration.VerifyServerEndpointsWithDiscovery;
            clientConfiguration.VerifyServerEndpointsWithDiscovery = false;
            try
            {
                ISession session = await new DefaultSessionFactory(Telemetry).CreateAsync(
                    config, configured, updateBeforeConnect, false, "selection-not-verified",
                    60000, new UserIdentity(), default).ConfigureAwait(false);
                try
                {
                    Assert.That(session.Connected, Is.True);
                    Assert.That(session.Endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.Sign));
                }
                finally
                {
                    await session.CloseAsync().ConfigureAwait(false);
                    session.Dispose();
                }
            }
            finally
            {
                clientConfiguration.VerifyServerEndpointsWithDiscovery = verify;
            }
        }

        /// <summary>
        /// A server may list its endpoints once per host name or network interface
        /// in GetEndpoints, and a discovery response may describe other server
        /// applications; CreateSession returns fewer endpoints with the same
        /// security options. The session is created (issue #5295).
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task EndpointsListedPerHostAndOtherApplicationsConnectAsync(bool updateBeforeConnect)
        {
            ApplicationConfiguration config = ClientFixture.Config;
            ArrayOf<EndpointDescription> honest = await ClientFixture
                .GetEndpointsAsync(ServerUrl).ConfigureAwait(false);

            EndpointDescription[] perHost = honest.ToArray()!
                .Select(e =>
                {
                    EndpointDescription copy = CoreUtils.Clone(e)!;
                    copy.EndpointUrl = new UriBuilder(copy.EndpointUrl!) { Host = "192.0.2.10" }.ToString();
                    return copy;
                })
                .ToArray();
            EndpointDescription otherApplication = CoreUtils.Clone(honest[0])!;
            otherApplication.Server = CoreUtils.Clone(otherApplication.Server)!;
            otherApplication.Server.ApplicationUri = "urn:localhost:other-server";
            otherApplication.SecurityMode = MessageSecurityMode.None;
            otherApplication.SecurityPolicyUri = SecurityPolicies.None;
            otherApplication.SecurityLevel = 0;
            ArrayOf<EndpointDescription> discovery =
            [
                .. honest.ToArray()!.Select(e => CoreUtils.Clone(e)!),
                .. perHost,
                otherApplication
            ];

            EndpointDescription? selected = CoreClientUtils.SelectEndpoint(
                config, ServerUrl, discovery, useSecurity: true, Telemetry);
            Assert.That(selected, Is.Not.Null);
            Assert.That(selected!.Server.ApplicationUri, Is.Not.EqualTo(otherApplication.Server.ApplicationUri));

            // connect to the address the client used, as SelectEndpointAsync does.
            selected.EndpointUrl = new UriBuilder(selected.EndpointUrl!)
            {
                Host = ServerUrl.IdnHost,
                Port = ServerUrl.Port
            }.ToString();
            SetSelectionEndpoints(selected, discovery);

            var configured = new ConfiguredEndpoint(null, selected, EndpointConfiguration.Create(config));
            ISession session = await new DefaultSessionFactory(Telemetry).CreateAsync(
                config, configured, updateBeforeConnect, false, "selection-per-host",
                60000, new UserIdentity(), default).ConfigureAwait(false);
            try
            {
                Assert.That(session.Connected, Is.True);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
                session.Dispose();
            }
        }

        /// <summary>
        /// Listing endpoints per host does not hide a downgrade: a discovery reply
        /// that repeats the endpoints per host but lowers the security level of the
        /// SignAndEncrypt endpoints is still refused.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AlteredSecurityLevelIsRefusedAlsoWhenListedPerHostAsync(bool updateBeforeConnect)
        {
            ApplicationConfiguration config = ClientFixture.Config;
            ArrayOf<EndpointDescription> honest = await ClientFixture
                .GetEndpointsAsync(ServerUrl).ConfigureAwait(false);

            EndpointDescription[] altered = honest.ToArray()!
                .Concat(honest.ToArray()!)
                .Select(e => CoreUtils.Clone(e)!)
                .ToArray();
            foreach (EndpointDescription endpoint in altered
                .Where(e => e.SecurityMode == MessageSecurityMode.SignAndEncrypt))
            {
                endpoint.SecurityLevel = 0;
            }
            ArrayOf<EndpointDescription> discovery = altered;

            EndpointDescription? selected = CoreClientUtils.SelectEndpoint(
                config, ServerUrl, discovery, useSecurity: true, Telemetry);
            Assert.That(selected, Is.Not.Null);
            SetSelectionEndpoints(selected!, discovery);
            var configured = new ConfiguredEndpoint(null, selected!, EndpointConfiguration.Create(config));

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                ISession session = await new DefaultSessionFactory(Telemetry).CreateAsync(
                    config, configured, updateBeforeConnect, false, "selection-per-host-altered",
                    60000, new UserIdentity(), default).ConfigureAwait(false);
                session.Dispose();
            }))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        private static void SetSelectionEndpoints(EndpointDescription selected, ArrayOf<EndpointDescription> endpoints)
        {
            MethodInfo setSelection = typeof(ConfiguredEndpoint).GetMethod(
                "SetSelectionEndpoints",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.That(setSelection, Is.Not.Null);
            setSelection.Invoke(null, [selected, endpoints]);
        }

        /// <summary>
        /// A selection list whose user token policies differ from the server's
        /// is refused as well, also when the channel security options match.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task UserTokenPoliciesThatDifferFromTheSelectionAreRefusedAsync(bool updateBeforeConnect)
        {
            ApplicationConfiguration config = ClientFixture.Config;
            ArrayOf<EndpointDescription> honest = await ClientFixture
                .GetEndpointsAsync(ServerUrl).ConfigureAwait(false);

            // the same endpoints, each with one user token policy more.
            EndpointDescription[] changed = honest.ToArray()!
                .Select(e => CoreUtils.Clone(e)!)
                .ToArray();
            foreach (EndpointDescription endpoint in changed)
            {
                endpoint.UserIdentityTokens =
                [
                    .. endpoint.UserIdentityTokens.ToArray()!,
                    new UserTokenPolicy(UserTokenType.UserName)
                    {
                        PolicyId = "not-offered",
                        SecurityPolicyUri = SecurityPolicies.None
                    }
                ];
            }
            ArrayOf<EndpointDescription> partial = changed;
            EndpointDescription? selected = CoreClientUtils.SelectEndpoint(
                config, ServerUrl, partial, useSecurity: true, Telemetry);
            Assert.That(selected, Is.Not.Null);

            typeof(ConfiguredEndpoint).GetMethod(
                "SetSelectionEndpoints",
                BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [selected, partial]);

            var configured = new ConfiguredEndpoint(
                null, selected!, EndpointConfiguration.Create(config));

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                ISession session = await new DefaultSessionFactory(Telemetry).CreateAsync(
                    config, configured, updateBeforeConnect, false, "selection-token-mismatch",
                    60000, new UserIdentity(), default).ConfigureAwait(false);
                session.Dispose();
            }))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }
    }
}
