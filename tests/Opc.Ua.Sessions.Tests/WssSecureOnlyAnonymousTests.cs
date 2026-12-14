// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET5_0_OR_GREATER

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Sessions.Tests
{
    /// <summary>
    /// Tests for a server that hosts an <c>opc.wss</c> endpoint with
    /// <see cref="ServerConfiguration.HttpsMutualTls"/> disabled, an
    /// Anonymous user-token policy, and no None security policy. The WSS
    /// profiles (binary, JSON and OpenAPI) follow the configured security
    /// policies and do not offer or accept Anonymous.
    /// </summary>
    [TestFixture]
    [Category("WssJsonIntegration")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class WssSecureOnlyAnonymousTests
    {
        private const int kMaxTimeout = 30_000;
        private ITelemetryContext m_telemetry;
        private ServerFixture<ReferenceServer> m_serverFixture;
        private ClientFixture m_clientFixture;
        private ReferenceServer m_server;
        private string m_pkiRoot;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();

            m_serverFixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AutoAccept = true,
                SecurityNone = false,
                UriScheme = Utils.UriSchemeOpcWss,
                HttpsMutualTls = false,
                TraceMasks = Utils.TraceMasks.Error | Utils.TraceMasks.Security
            };
            m_server = await m_serverFixture.StartAsync(m_pkiRoot).ConfigureAwait(false);

            m_clientFixture = new ClientFixture(telemetry: m_telemetry);
            await m_clientFixture.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            m_clientFixture?.Dispose();
            if (m_serverFixture != null)
            {
                await m_serverFixture.StopAsync().ConfigureAwait(false);
            }
            try
            {
                if (m_pkiRoot != null && Directory.Exists(m_pkiRoot))
                {
                    Directory.Delete(m_pkiRoot, recursive: true);
                }
            }
            catch
            {
                // best-effort cleanup
            }
        }

        [Test]
        public void ConfigurationIsSecureOnlyWithAnonymousPolicy()
        {
            ServerConfiguration serverConfiguration = m_serverFixture.Config.ServerConfiguration!;
            Assert.That(serverConfiguration.HttpsMutualTls, Is.False);
            Assert.That(
                serverConfiguration.SecurityPolicies.ToArray()!,
                Has.None.Matches<ServerSecurityPolicy>(p => p is not null && p.SecurityMode == MessageSecurityMode.None));
            Assert.That(
                serverConfiguration.UserTokenPolicies.ToArray()!,
                Has.Some.Matches<UserTokenPolicy>(p => p is not null && p.TokenType == UserTokenType.Anonymous));
        }

        [TestCase(Profiles.UaWssTransport)]
        [TestCase(Profiles.UaWssJsonTransport)]
        [TestCase(Profiles.WssOpenApiTransport)]
        public void WssEndpointsDoNotAdvertiseAnonymous(string transportProfileUri)
        {
            EndpointDescription[] endpoints = m_server.GetEndpoints()
                .ToArray()!
                .Where(ep => string.Equals(ep.TransportProfileUri, transportProfileUri, StringComparison.Ordinal))
                .ToArray();
            Assert.That(endpoints, Is.Not.Empty, $"No {transportProfileUri} endpoint advertised.");
            foreach (EndpointDescription endpoint in endpoints)
            {
                Assert.That(endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.None));
                Assert.That(
                    endpoint.UserIdentityTokens.ToArray()!,
                    Has.None.Matches<UserTokenPolicy>(token => token is not null && token.TokenType == UserTokenType.Anonymous),
                    $"{transportProfileUri} advertises Anonymous without a None security policy.");
            }
        }

        [TestCase(Profiles.UaWssTransport)]
        [TestCase(Profiles.UaWssJsonTransport)]
        public async Task AnonymousSessionIsRejectedByServerAsync(string transportProfileUri)
        {
            EndpointDescription advertised = m_server.GetEndpoints()
                .ToArray()!
                .First(ep =>
                    string.Equals(ep.TransportProfileUri, transportProfileUri, StringComparison.Ordinal) &&
                    ep.SecurityMode == MessageSecurityMode.None);

            // The PolicyId the server assigns to its configured Anonymous
            // policy on a None endpoint.
            var probe = new EndpointDescription
            {
                EndpointUrl = advertised.EndpointUrl,
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None
            };
            UserTokenPolicy anonymous = m_server
                .GetUserTokenPolicies(m_serverFixture.Config, probe)
                .ToArray()!
                .First(p => p is not null && p.TokenType == UserTokenType.Anonymous);

            // Drive CreateSession and ActivateSession directly, without a
            // client application certificate, so the client-side endpoint
            // checks of Session do not hide the server's decision.
            var configuration = EndpointConfiguration.Create(m_clientFixture.Config);
            configuration.OperationTimeout = kMaxTimeout;
            var endpoint = new ConfiguredEndpoint(null!, advertised, configuration);
            using ITransportChannel channel = await m_clientFixture
                .CreateChannelAsync(endpoint, updateBeforeConnect: false)
                .ConfigureAwait(false);
            using var client = new SessionClient(channel, m_telemetry);

            CreateSessionResponse created = await client.CreateSessionAsync(
                NewRequestHeader(1, default),
                new ApplicationDescription
                {
                    ApplicationUri = "urn:test:WssSecureOnlyAnonymous",
                    ApplicationName = LocalizedText.From("WssSecureOnlyAnonymous"),
                    ApplicationType = ApplicationType.Client
                },
                advertised.Server.ApplicationUri,
                advertised.EndpointUrl,
                "WssSecureOnlyAnonymous",
                ByteString.From(new byte[32]),
                default,
                60_000,
                0,
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(created.AuthenticationToken.IsNull, Is.False);

            StatusCode activateResult;
            try
            {
                ActivateSessionResponse activated = await client.ActivateSessionAsync(
                    NewRequestHeader(2, created.AuthenticationToken),
                    new SignatureData(),
                    [],
                    [],
                    new ExtensionObject(new AnonymousIdentityToken
                    {
                        PolicyId = anonymous.PolicyId
                    }),
                    new SignatureData(),
                    CancellationToken.None).ConfigureAwait(false);
                activateResult = activated.ResponseHeader.ServiceResult;
            }
            catch (ServiceResultException sre)
            {
                activateResult = sre.StatusCode;
            }

            Assert.That(
                activateResult,
                Is.EqualTo(StatusCodes.BadIdentityTokenRejected),
                "Anonymous activation must be rejected without a None security policy.");
        }

        private static RequestHeader NewRequestHeader(uint handle, NodeId authenticationToken)
        {
            return new RequestHeader
            {
                Timestamp = DateTime.UtcNow,
                RequestHandle = handle,
                TimeoutHint = kMaxTimeout,
                AuthenticationToken = authenticationToken
            };
        }
    }
}

#endif // NET5_0_OR_GREATER
