// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Sessions.Tests
{
    /// <summary>
    /// Integration tests for client lockout functionality after failed authentication attempts.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("Security")]
    [Category("ClientLockout")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class ClientLockoutIntegrationTests
    {
        private ServerFixture<ReferenceServer> m_serverFixture;
        private ClientFixture m_clientFixture;
        private ReferenceServer m_server;
        private string m_pkiRoot;
        private Uri m_serverUrl;
        private ArrayOf<EndpointDescription> m_endpoints;
        private ITelemetryContext m_telemetry;

        // Leave margin for internal ActivateSession retries in reset-counter tests.
        private const int LockoutThreshold = 10;
        private const int PreResetFailedAttempts = 3;
        private const int PostResetFailedAttempts = 4;

        [SetUp]
        public async Task SetUpAsync()
        {
            //Restart server before every test to reset client lockout
            m_telemetry = NUnitTelemetryContext.Create();
            m_pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();

            m_serverFixture = new ServerFixture<ReferenceServer>
            (t => new ReferenceServer(t))
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                SecurityNone = true,
                AutoAccept = true,
                AllNodeManagers = false,
                OperationLimits = true
            };

            await m_serverFixture.LoadConfigurationAsync(m_pkiRoot).ConfigureAwait(false);

            m_serverFixture.Config.ServerConfiguration!.UserTokenPolicies +=
                new UserTokenPolicy(UserTokenType.UserName);
            m_serverFixture.Config.ServerConfiguration.MaxFailedAuthenticationAttempts = LockoutThreshold;

            m_server = await m_serverFixture.StartAsync().ConfigureAwait(false);
            m_server.TokenValidator = new TokenValidatorMock();

            m_clientFixture = new ClientFixture(false, false, m_telemetry);
            await m_clientFixture.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);

            m_serverUrl = new Uri($"{Utils.UriSchemeOpcTcp}://localhost:{m_serverFixture.Port}");

            var endpointConfiguration = EndpointConfiguration.Create();
            endpointConfiguration.OperationTimeout = 10000;

            using DiscoveryClient discoveryClient = await DiscoveryClient.CreateAsync(
                m_serverUrl,
                endpointConfiguration,
                m_telemetry).ConfigureAwait(false);

            m_endpoints = await discoveryClient.GetEndpointsAsync(default).ConfigureAwait(false);
        }

        [TearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_serverFixture != null)
            {
                await m_serverFixture.StopAsync().ConfigureAwait(false);
            }

            m_clientFixture?.Dispose();

            try
            {
                if (!string.IsNullOrEmpty(m_pkiRoot) && Directory.Exists(m_pkiRoot))
                {
                    Directory.Delete(m_pkiRoot, true);
                }
            }
            catch
            {
            }
        }

        [TestCase(MessageSecurityMode.None)]
        [TestCase(MessageSecurityMode.SignAndEncrypt)]
        public async Task LockoutDoesNotBlockOtherAccountsAsync(MessageSecurityMode securityMode)
        {
            EndpointDescription endpoint = m_endpoints.Find(e =>
                e.SecurityMode == securityMode &&
                (securityMode == MessageSecurityMode.None ||
                    e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256));
            Assert.That(endpoint, Is.Not.Null);

            var endpointConfiguration = EndpointConfiguration.Create(m_clientFixture.Config);
            var configuredEndpoint = new ConfiguredEndpoint(null, endpoint, endpointConfiguration);

            for (int attempt = 0; attempt < LockoutThreshold; attempt++)
            {
                try
                {
                    var identity = new UserIdentity("user1", "wrongpassword"u8.ToArray());
                    using ISession session = await m_clientFixture.SessionFactory.CreateAsync(
                        m_clientFixture.Config,
                        configuredEndpoint,
                        false,
                        false,
                        $"LockoutTestSession_{attempt}",
                        60000,
                        identity,
                        default).ConfigureAwait(false);

                    Assert.Fail("Session creation should have failed with invalid credentials");
                }
                catch (ServiceResultException ex)
                {
                    Assert.That(
                        ex.StatusCode == StatusCodes.BadIdentityTokenInvalid ||
                        ex.StatusCode == StatusCodes.BadIdentityTokenRejected ||
                        ex.StatusCode == StatusCodes.BadUserAccessDenied,
                        Is.True,
                        $"Attempt {attempt + 1}: Expected authentication failure, got {ex.StatusCode}");
                }
            }

            ServiceResultException lockoutException = await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                using ISession session = await m_clientFixture.SessionFactory.CreateAsync(
                    m_clientFixture.Config,
                    configuredEndpoint,
                    false,
                    false,
                    "LockoutTestSession_Final",
                    60000,
                    new UserIdentity("user1", System.Text.Encoding.UTF8.GetBytes("password")),
                    default).ConfigureAwait(false);
            });

            Assert.That(lockoutException, Is.Not.Null);
            Assert.That(lockoutException.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));

            using ISession otherUserSession = await m_clientFixture.SessionFactory.CreateAsync(
                m_clientFixture.Config,
                configuredEndpoint,
                false,
                false,
                "LockoutTestSession_OtherUser",
                60000,
                new UserIdentity("user2", "password1"u8.ToArray()),
                default).ConfigureAwait(false);
            Assert.That(otherUserSession.Connected, Is.True);
        }

        [Test]
        public async Task SuccessfulLoginBetweenBatchesOfFailuresAsync()
        {
            EndpointDescription endpoint = m_endpoints.Find(e => e.SecurityMode == MessageSecurityMode.None);
            Assert.That(endpoint, Is.Not.Null, "No endpoint with SecurityMode.None found");

            var endpointConfiguration = EndpointConfiguration.Create(m_clientFixture.Config);
            var configuredEndpoint = new ConfiguredEndpoint(null, endpoint, endpointConfiguration);

            for (int attempt = 0; attempt < PreResetFailedAttempts; attempt++)
            {
                try
                {
                    var identity = new UserIdentity("user1", "wrongpassword"u8.ToArray());
                    using ISession session = await m_clientFixture.SessionFactory.CreateAsync(
                        m_clientFixture.Config,
                        configuredEndpoint,
                        false,
                        false,
                        $"ResetTestSession_{attempt}",
                        60000,
                        identity,
                        default).ConfigureAwait(false);
                }
                catch (ServiceResultException)
                {
                }
            }

            // A successful non-anonymous login resets the lockout counter.
            // Anonymous logins do not reset the counter to prevent lockout bypass.
            {
                var successIdentity = new UserIdentity("user1", System.Text.Encoding.UTF8.GetBytes("password"));
                using ISession successSession = await m_clientFixture.SessionFactory.CreateAsync(
                    m_clientFixture.Config,
                    configuredEndpoint,
                    false,
                    false,
                    "ResetTestSession_Success",
                    60000,
                    successIdentity,
                    default).ConfigureAwait(false);
                Assert.That(successSession, Is.Not.Null);
                Assert.That(successSession.Connected, Is.True);
            }

            for (int attempt = 0; attempt < PostResetFailedAttempts; attempt++)
            {
                try
                {
                    var identity = new UserIdentity("user1", "wrongpassword"u8.ToArray());
                    using ISession session = await m_clientFixture.SessionFactory.CreateAsync(
                        m_clientFixture.Config,
                        configuredEndpoint,
                        false,
                        false,
                        $"PostResetTestSession_{attempt}",
                        60000,
                        identity,
                        default).ConfigureAwait(false);
                }
                catch (ServiceResultException)
                {
                }
            }

            // Login still succeeds after the second batch of failures.
            {
                var successIdentity = new UserIdentity("user1", System.Text.Encoding.UTF8.GetBytes("password"));
                using ISession successSession = await m_clientFixture.SessionFactory.CreateAsync(
                    m_clientFixture.Config,
                    configuredEndpoint,
                    false,
                    false,
                    "ResetTestSession_Success2",
                    60000,
                    successIdentity,
                    default).ConfigureAwait(false);
                Assert.That(successSession, Is.Not.Null);
                Assert.That(successSession.Connected, Is.True);
            }
        }

        [Test]
        public async Task AnonymousLoginNeitherInheritsNorClearsAccountLockoutAsync()
        {
            EndpointDescription endpoint = m_endpoints.Find(e => e.SecurityMode == MessageSecurityMode.None);
            Assert.That(endpoint, Is.Not.Null, "No endpoint with SecurityMode.None found");

            var endpointConfiguration = EndpointConfiguration.Create(m_clientFixture.Config);
            var configuredEndpoint = new ConfiguredEndpoint(null, endpoint, endpointConfiguration);

            for (int attempt = 0; attempt < LockoutThreshold; attempt++)
            {
                try
                {
                    var identity = new UserIdentity("user1", "wrongpassword"u8.ToArray());
                    using ISession session = await m_clientFixture.SessionFactory.CreateAsync(
                        m_clientFixture.Config,
                        configuredEndpoint,
                        false,
                        false,
                        $"AnonLockoutTestSession_{attempt}",
                        60000,
                        identity,
                        default).ConfigureAwait(false);
                }
                catch (ServiceResultException)
                {
                }
            }

            using ISession anonSession = await m_clientFixture.SessionFactory.CreateAsync(
                m_clientFixture.Config,
                configuredEndpoint,
                false,
                false,
                "AnonTestSession",
                60000,
                new UserIdentity(),
                default).ConfigureAwait(false);
            Assert.That(anonSession.Connected, Is.True);

            ServiceResultException lockoutException = await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                using ISession session = await m_clientFixture.SessionFactory.CreateAsync(
                m_clientFixture.Config,
                configuredEndpoint,
                false,
                false,
                "AnonTestSession_LockedAccount",
                60000,
                new UserIdentity("user1", "password"u8.ToArray()),
                default).ConfigureAwait(false);
            });

            Assert.That(lockoutException, Is.Not.Null);
            Assert.That(lockoutException.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }
    }
}
