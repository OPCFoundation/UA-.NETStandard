// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Server.Tests.Diagnostics;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests for client lockout functionality after failed authentication attempts.
    /// </summary>
    [TestFixture]
    [Category("Session")]
    [Category("Security")]
    public class ClientLockoutTests
    {
        private ServerFixture<StandardServer> m_fixture;
        private AuditReferenceServer m_server;

        /// <summary>
        /// Starts the reference server with anonymous and username policies for authentication lockout tests.
        /// </summary>
        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_fixture = new ServerFixture<StandardServer>(t => new AuditReferenceServer(t));
            await m_fixture.LoadConfigurationAsync().ConfigureAwait(false);
            m_fixture.Config.ServerConfiguration!.UserTokenPolicies =
            [
                new UserTokenPolicy(UserTokenType.Anonymous),
                new UserTokenPolicy(UserTokenType.UserName)
            ];
            m_server = (AuditReferenceServer)await m_fixture.StartAsync().ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            await m_fixture.StopAsync().ConfigureAwait(false);
        }

        [TearDown]
        public void ClearAuthenticationLockouts()
        {
            Opc.Ua.Server.SessionManager.Require(m_server.CurrentInstance.SessionManager).ClearAuthenticationLockouts();
        }

        [Test]
        public async Task FailedAuthenticationAttemptsAreTrackedAsync()
        {
            const string sessionName = nameof(FailedAuthenticationAttemptsAreTrackedAsync);
            ArrayOf<EndpointDescription> endpoints = m_server.GetEndpoints();
            EndpointDescription endpoint = FindTcpEndpoint(endpoints);

            SecureChannelContext secureChannelContext = CreateSecureChannelContext(sessionName, endpoint);
            var requestHeader = new RequestHeader();

            CreateSessionResponse createResponse = await m_server.CreateSessionAsync(
                secureChannelContext,
                requestHeader,
                null,
                null,
                null,
                sessionName,
                default,
                default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize,
                RequestLifetime.None).ConfigureAwait(false);

            ServerFixtureUtils.ValidateResponse(createResponse.ResponseHeader);
            requestHeader.AuthenticationToken = createResponse.AuthenticationToken;

            var invalidToken = new UserNameIdentityToken
            {
                UserName = "invaliduser",
                Password = System.Text.Encoding.UTF8.GetBytes("wrongpassword").ToByteString(),
                PolicyId = "0"
            };

            for (int i = 0; i < 4; i++)
            {
                ServiceResultException exception = await Assert.ThrowsAsync<ServiceResultException>(async () => await m_server.ActivateSessionAsync(
                        secureChannelContext,
                        requestHeader,
                        createResponse.ServerSignature,
                        [],
                        [],
                        new ExtensionObject(invalidToken),
                        null,
                        RequestLifetime.None).ConfigureAwait(false));

                Assert.That(exception, Is.Not.Null);
                Assert.That(
                    exception.StatusCode == StatusCodes.BadIdentityTokenInvalid ||
                    exception.StatusCode == StatusCodes.BadIdentityTokenRejected ||
                    exception.StatusCode == StatusCodes.BadUserAccessDenied,
                    Is.True,
                    $"Expected authentication failure status code, got {exception.StatusCode}");
            }

            await m_server.CloseSessionAsync(
                secureChannelContext,
                requestHeader,
                true,
                RequestLifetime.None).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Security Invalid user token | 001")]
        [Property("Compliance", "Security User Name Password | 014")]
        public async Task ClientIsLockedOutAfterFiveFailedAttemptsAsync()
        {
            const string sessionName = nameof(ClientIsLockedOutAfterFiveFailedAttemptsAsync);
            ArrayOf<EndpointDescription> endpoints = m_server.GetEndpoints();
            EndpointDescription endpoint = FindTcpEndpoint(endpoints);
            UserTokenPolicy userNamePolicy = endpoint.UserIdentityTokens.Find(
                policy => policy.TokenType == UserTokenType.UserName)
                ?? throw new AssertionException("The endpoint must advertise a Username token policy.");
            userNamePolicy.SecurityPolicyUri = SecurityPolicies.None;

            SecureChannelContext secureChannelContext = CreateSecureChannelContext(
                sessionName, endpoint, IPAddress.Parse("192.0.2.10"));
            var requestHeader = new RequestHeader
            {
                ReturnDiagnostics = (uint)DiagnosticsMasks.ServiceLocalizedText
            };

            CreateSessionResponse createResponse = await m_server.CreateSessionAsync(
                secureChannelContext,
                requestHeader,
                null,
                null,
                null,
                sessionName,
                default,
                default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize,
                RequestLifetime.None).ConfigureAwait(false);

            ServerFixtureUtils.ValidateResponse(createResponse.ResponseHeader);
            requestHeader.AuthenticationToken = createResponse.AuthenticationToken;

            var invalidToken = new UserNameIdentityToken
            {
                UserName = "user1",
                Password = System.Text.Encoding.UTF8.GetBytes("wrongpassword").ToByteString(),
                PolicyId = userNamePolicy.PolicyId
            };

            var validToken = new UserNameIdentityToken
            {
                UserName = "user1",
                Password = System.Text.Encoding.UTF8.GetBytes("password").ToByteString(),
                PolicyId = userNamePolicy.PolicyId
            };

            for (int i = 0; i < 5; i++)
            {
                ServiceResultException rejected = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.ActivateSessionAsync(
                        secureChannelContext,
                        requestHeader,
                        createResponse.ServerSignature,
                        [],
                        [],
                        new ExtensionObject(invalidToken),
                        null,
                        RequestLifetime.None).ConfigureAwait(false));
                Assert.That(rejected.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }

            CreateSessionResponse newCreateResponse = await m_server.CreateSessionAsync(
                secureChannelContext,
                requestHeader,
                null,
                null,
                null,
                sessionName + "_2",
                default,
                default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize,
                RequestLifetime.None).ConfigureAwait(false);

            ServerFixtureUtils.ValidateResponse(newCreateResponse.ResponseHeader);
            requestHeader.AuthenticationToken = newCreateResponse.AuthenticationToken;

            int auditCount = m_server.Sink.Count;
            ServiceResultException lockoutException = await Assert.ThrowsAsync<ServiceResultException>(async () => await m_server.ActivateSessionAsync(
                    secureChannelContext,
                    requestHeader,
                    newCreateResponse.ServerSignature,
                    [],
                    [],
                    new ExtensionObject(validToken),
                    null,
                    RequestLifetime.None).ConfigureAwait(false));

            Assert.That(lockoutException, Is.Not.Null);
            Assert.That(lockoutException.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(lockoutException.Message, Does.Contain("Too many failed authentication attempts"));
            AuditActivateSessionEventState audit = m_server.Sink.Snapshot()
                .Skip(auditCount)
                .OfType<AuditActivateSessionEventState>()
                .Single();
            Assert.That(audit.Status!.Value, Is.False);
            Assert.That(audit.ClientUserId!.Value, Is.EqualTo("user1"));
            Assert.That(audit.Message!.Value.Text, Does.Contain("Too many failed authentication attempts"));

            var otherUser = new UserNameIdentityToken
            {
                UserName = "user2",
                Password = "password1"u8.ToArray().ToByteString(),
                PolicyId = userNamePolicy.PolicyId
            };
            ActivateSessionResponse response = await m_server.ActivateSessionAsync(
                secureChannelContext,
                requestHeader,
                newCreateResponse.ServerSignature,
                [],
                [],
                new ExtensionObject(otherUser),
                null,
                RequestLifetime.None).ConfigureAwait(false);
            ServerFixtureUtils.ValidateResponse(response.ResponseHeader);

            await m_server.CloseSessionAsync(
                secureChannelContext,
                requestHeader,
                true,
                RequestLifetime.None).ConfigureAwait(false);
        }

        [TestCase(1)]
        [TestCase(64)]
        public async Task SaturatedLockoutTrackingRejectsUntrackedAccountsAsync(int originCount)
        {
            const string sessionName = nameof(SaturatedLockoutTrackingRejectsUntrackedAccountsAsync);
            EndpointDescription endpoint = FindTcpEndpoint(m_server.GetEndpoints());
            UserTokenPolicy policy = endpoint.UserIdentityTokens.Find(
                item => item.TokenType == UserTokenType.UserName)
                ?? throw new AssertionException("The endpoint must advertise a Username token policy.");
            policy.SecurityPolicyUri = SecurityPolicies.None;
            SecureChannelContext context = CreateSecureChannelContext(
                sessionName, endpoint, IPAddress.Parse("192.0.2.1"));
            var header = new RequestHeader
            {
                ReturnDiagnostics = (uint)DiagnosticsMasks.ServiceLocalizedText
            };
            CreateSessionResponse session = await m_server.CreateSessionAsync(
                context, header, null, null, null, sessionName, default, default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize,
                RequestLifetime.None).ConfigureAwait(false);
            header.AuthenticationToken = session.AuthenticationToken;

            var token = new UserNameIdentityToken
            {
                Password = "wrongpassword"u8.ToArray().ToByteString(),
                PolicyId = policy.PolicyId
            };
            for (int origin = 0; origin < originCount; origin++)
            {
                context = CreateSecureChannelContext(
                    sessionName, endpoint, IPAddress.Parse($"192.0.2.{origin + 1}"));
                for (int account = 0; account < 256; account++)
                {
                    token.UserName = $"invalid-{account}";
                    ServiceResultException failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                        await m_server.ActivateSessionAsync(
                            context, header, session.ServerSignature, [], [],
                            new ExtensionObject(token), null, RequestLifetime.None).ConfigureAwait(false));
                    Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                    Assert.That(failure.Message, Does.Not.Contain("tracking is temporarily at capacity"));
                }
            }

            token.UserName = "user1";
            token.Password = "password"u8.ToArray().ToByteString();
            ServiceResultException rejected = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_server.ActivateSessionAsync(
                    context, header, session.ServerSignature, [], [],
                    new ExtensionObject(token), null, RequestLifetime.None).ConfigureAwait(false));
            Assert.That(rejected.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(rejected.Message, Does.Contain("tracking is temporarily at capacity"));

            context = CreateSecureChannelContext(sessionName, endpoint, IPAddress.Parse("192.0.2.254"));
            if (originCount == 64)
            {
                rejected = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.ActivateSessionAsync(
                        context, header, session.ServerSignature, [], [],
                        new ExtensionObject(token), null, RequestLifetime.None).ConfigureAwait(false));
                Assert.That(rejected.Message, Does.Contain("tracking is temporarily at capacity"));
                Opc.Ua.Server.SessionManager.Require(m_server.CurrentInstance.SessionManager).ClearAuthenticationLockouts();
            }

            ActivateSessionResponse activated = await m_server.ActivateSessionAsync(
                context, header, session.ServerSignature, [], [],
                new ExtensionObject(token), null, RequestLifetime.None).ConfigureAwait(false);
            ServerFixtureUtils.ValidateResponse(activated.ResponseHeader);
            await m_server.CloseSessionAsync(context, header, true, RequestLifetime.None).ConfigureAwait(false);
        }

        [Test]
        public async Task SaturatedValidationTrackingRejectsUntrackedOriginsBeforeValidationAsync()
        {
            const string sessionName = nameof(SaturatedValidationTrackingRejectsUntrackedOriginsBeforeValidationAsync);
            EndpointDescription endpoint = FindTcpEndpoint(m_server.GetEndpoints());
            SecureChannelContext context = CreateSecureChannelContext(
                sessionName, endpoint, IPAddress.Parse("10.0.0.1"));
            var header = new RequestHeader
            {
                ReturnDiagnostics = (uint)DiagnosticsMasks.ServiceLocalizedText
            };
            CreateSessionResponse session = await m_server.CreateSessionAsync(
                context, header, null, null, null, sessionName, default, default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize,
                RequestLifetime.None).ConfigureAwait(false);
            header.AuthenticationToken = session.AuthenticationToken;
            var invalidToken = new ExtensionObject(new UserNameIdentityToken { PolicyId = "unknown" });

            for (int i = 0; i < 16384; i++)
            {
                context = CreateSecureChannelContext(
                    sessionName, endpoint, IPAddress.Parse($"10.0.{i / 256}.{i % 256}"));
                ServiceResultException failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.ActivateSessionAsync(
                        context, header, session.ServerSignature, [], [],
                        invalidToken, null, RequestLifetime.None).ConfigureAwait(false));
                Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenInvalid));
            }

            context = CreateSecureChannelContext(sessionName, endpoint, IPAddress.Parse("10.1.0.1"));
            ServiceResultException rejected = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_server.ActivateSessionAsync(
                    context, header, session.ServerSignature, [], [],
                    invalidToken, null, RequestLifetime.None).ConfigureAwait(false));
            Assert.That(rejected.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(rejected.Message, Does.Contain("tracking is temporarily at capacity"));

            Opc.Ua.Server.SessionManager.Require(m_server.CurrentInstance.SessionManager).ClearAuthenticationLockouts();
            rejected = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_server.ActivateSessionAsync(
                    context, header, session.ServerSignature, [], [],
                    invalidToken, null, RequestLifetime.None).ConfigureAwait(false));
            Assert.That(rejected.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenInvalid));
            await m_server.CloseSessionAsync(context, header, true, RequestLifetime.None).ConfigureAwait(false);
        }

        [Test]
        public async Task PerOriginSaturationRaceBlocksOnlyUntrackedAccountsFromThatOriginAsync()
        {
            const string sessionName = nameof(PerOriginSaturationRaceBlocksOnlyUntrackedAccountsFromThatOriginAsync);
            EndpointDescription endpoint = FindTcpEndpoint(m_server.GetEndpoints());
            UserTokenPolicy policy = endpoint.UserIdentityTokens.Find(
                item => item.TokenType == UserTokenType.UserName)
                ?? throw new AssertionException("The endpoint must advertise a Username token policy.");
            policy.SecurityPolicyUri = SecurityPolicies.None;
            IPAddress peer = IPAddress.Parse("192.0.2.1");
            SecureChannelContext first = CreateSecureChannelContext(sessionName, endpoint, peer);
            SecureChannelContext second = CreateSecureChannelContext(sessionName + "2", endpoint, peer);
            var firstHeader = new RequestHeader
            {
                ReturnDiagnostics = (uint)DiagnosticsMasks.ServiceLocalizedText
            };
            var secondHeader = new RequestHeader
            {
                ReturnDiagnostics = (uint)DiagnosticsMasks.ServiceLocalizedText
            };
            CreateSessionResponse firstSession = await m_server.CreateSessionAsync(
                first, firstHeader, null, null, null, sessionName, default, default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize, RequestLifetime.None).ConfigureAwait(false);
            CreateSessionResponse secondSession = await m_server.CreateSessionAsync(
                second, secondHeader, null, null, null, sessionName + "2", default, default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize, RequestLifetime.None).ConfigureAwait(false);
            firstHeader.AuthenticationToken = firstSession.AuthenticationToken;
            secondHeader.AuthenticationToken = secondSession.AuthenticationToken;

            var token = new UserNameIdentityToken
            {
                UserName = "user1",
                Password = "wrongpassword"u8.ToArray().ToByteString(),
                PolicyId = policy.PolicyId
            };
            for (int i = 0; i < 255; i++)
            {
                if (i > 0)
                {
                    token.UserName = $"invalid-{i}";
                }
                await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.ActivateSessionAsync(
                        first, firstHeader, firstSession.ServerSignature, [], [],
                        new ExtensionObject(token), null, RequestLifetime.None).ConfigureAwait(false));
            }

            var pausedToken = new UserNameIdentityToken
            {
                UserName = "invalid-paused",
                Password = token.Password,
                PolicyId = policy.PolicyId
            };
            LockoutTestSessionManager manager = m_server.LockoutManager;
            manager.PauseAuthentication = true;
            Task<ActivateSessionResponse> paused = m_server.ActivateSessionAsync(
                second, secondHeader, secondSession.ServerSignature, [], [],
                new ExtensionObject(pausedToken), null, RequestLifetime.None).AsTask();
            try
            {
                await manager.AuthenticationPaused.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                token.UserName = "invalid-last";
                await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.ActivateSessionAsync(
                        first, firstHeader, firstSession.ServerSignature, [], [],
                        new ExtensionObject(token), null, RequestLifetime.None).ConfigureAwait(false));
            }
            finally
            {
                manager.ResumeAuthentication.TrySetResult(true);
            }
            await Assert.ThrowsAsync<ServiceResultException>(async () => await paused.ConfigureAwait(false));

            token.UserName = "user1";
            token.Password = "password"u8.ToArray().ToByteString();
            ActivateSessionResponse activated = await m_server.ActivateSessionAsync(
                first, firstHeader, firstSession.ServerSignature, [], [],
                new ExtensionObject(token), null, RequestLifetime.None).ConfigureAwait(false);
            ServerFixtureUtils.ValidateResponse(activated.ResponseHeader);

            token.UserName = "user2";
            token.Password = "password1"u8.ToArray().ToByteString();
            ServiceResultException rejected = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_server.ActivateSessionAsync(
                    second, secondHeader, secondSession.ServerSignature, [], [],
                    new ExtensionObject(token), null, RequestLifetime.None).ConfigureAwait(false));
            Assert.That(rejected.Message, Does.Contain("tracking is temporarily at capacity"));

            SecureChannelContext otherOrigin = CreateSecureChannelContext(
                sessionName + "3", endpoint, IPAddress.Parse("192.0.2.2"));
            var otherHeader = new RequestHeader();
            CreateSessionResponse otherSession = await m_server.CreateSessionAsync(
                otherOrigin, otherHeader, null, null, null, sessionName + "3", default, default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize,
                RequestLifetime.None).ConfigureAwait(false);
            otherHeader.AuthenticationToken = otherSession.AuthenticationToken;
            activated = await m_server.ActivateSessionAsync(
                otherOrigin, otherHeader, otherSession.ServerSignature, [], [],
                new ExtensionObject(token), null, RequestLifetime.None).ConfigureAwait(false);
            ServerFixtureUtils.ValidateResponse(activated.ResponseHeader);
            await m_server.CloseSessionAsync(otherOrigin, otherHeader, true, RequestLifetime.None).ConfigureAwait(false);

            Opc.Ua.Server.SessionManager.Require(m_server.CurrentInstance.SessionManager).ClearAuthenticationLockouts();
            activated = await m_server.ActivateSessionAsync(
                second, secondHeader, secondSession.ServerSignature, [], [],
                new ExtensionObject(token), null, RequestLifetime.None).ConfigureAwait(false);
            ServerFixtureUtils.ValidateResponse(activated.ResponseHeader);
            await m_server.CloseSessionAsync(first, firstHeader, true, RequestLifetime.None).ConfigureAwait(false);
            await m_server.CloseSessionAsync(second, secondHeader, true, RequestLifetime.None).ConfigureAwait(false);
        }

        [TestCase(true)]
        [TestCase(false)]
        [Property("Compliance", "Security User Name Password | 013")]
        public async Task UnsecuredLockoutUsesObservedPeerInsteadOfApplicationUriAsync(bool hasPeerAddress)
        {
            const string sessionName = nameof(UnsecuredLockoutUsesObservedPeerInsteadOfApplicationUriAsync);
            ArrayOf<EndpointDescription> endpoints = m_server.GetEndpoints();
            EndpointDescription endpoint = FindTcpEndpoint(endpoints);
            UserTokenPolicy userNamePolicy = endpoint.UserIdentityTokens.Find(
                policy => policy.TokenType == UserTokenType.UserName)
                ?? throw new AssertionException("The endpoint must advertise a Username token policy.");
            userNamePolicy.SecurityPolicyUri = SecurityPolicies.None;
            var invalidToken = new UserNameIdentityToken
            {
                UserName = "user1",
                Password = System.Text.Encoding.UTF8.GetBytes("wrongpassword").ToByteString(),
                PolicyId = userNamePolicy.PolicyId
            };
            var validToken = new UserNameIdentityToken
            {
                UserName = "user1",
                Password = System.Text.Encoding.UTF8.GetBytes("password").ToByteString(),
                PolicyId = userNamePolicy.PolicyId
            };

            for (int i = 0; i < 5; i++)
            {
                SecureChannelContext firstContext = CreateSecureChannelContext(
                    hasPeerAddress ? sessionName + i : "shared-listener",
                    endpoint,
                    (hasPeerAddress ? IPAddress.Loopback : null)!);
                var firstHeader = new RequestHeader();
                CreateSessionResponse firstSession = await m_server.CreateSessionAsync(
                    firstContext,
                    firstHeader,
                    new ApplicationDescription { ApplicationUri = "urn:attacker:" + i },
                    null,
                    null,
                    sessionName + i,
                    default,
                    default,
                    ServerFixtureUtils.DefaultSessionTimeout,
                    ServerFixtureUtils.DefaultMaxResponseMessageSize,
                    RequestLifetime.None).ConfigureAwait(false);
                firstHeader.AuthenticationToken = firstSession.AuthenticationToken;
                ServiceResultException rejected = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.ActivateSessionAsync(
                        firstContext,
                        firstHeader,
                        firstSession.ServerSignature,
                        [],
                        [],
                        new ExtensionObject(invalidToken),
                        null,
                        RequestLifetime.None).ConfigureAwait(false));
                Assert.That(rejected.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                await m_server.CloseSessionAsync(
                    firstContext,
                    firstHeader,
                    true,
                    RequestLifetime.None).ConfigureAwait(false);
            }

            SecureChannelContext victimContext = CreateSecureChannelContext(
                hasPeerAddress ? sessionName + "-victim" : "shared-listener",
                endpoint,
                (hasPeerAddress ? IPAddress.Loopback : null)!);
            var victimHeader = new RequestHeader
            {
                ReturnDiagnostics = (uint)DiagnosticsMasks.ServiceLocalizedText
            };
            CreateSessionResponse victimSession = await m_server.CreateSessionAsync(
                victimContext,
                victimHeader,
                new ApplicationDescription { ApplicationUri = "urn:legitimate-client" },
                null,
                null,
                sessionName + "-victim",
                default,
                default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize,
                RequestLifetime.None).ConfigureAwait(false);
            victimHeader.AuthenticationToken = victimSession.AuthenticationToken;

            async Task<ActivateSessionResponse> ActivateVictimAsync()
            {
                return await m_server.ActivateSessionAsync(
                    victimContext,
                    victimHeader,
                    victimSession.ServerSignature,
                    [],
                    [],
                    new ExtensionObject(validToken),
                    null,
                    RequestLifetime.None).ConfigureAwait(false);
            }

            if (hasPeerAddress)
            {
                ServiceResultException exception = await Assert.ThrowsAsync<ServiceResultException>(ActivateVictimAsync);
                Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(exception.Message, Does.Contain("Too many failed authentication attempts"));
            }
            else
            {
                ActivateSessionResponse activated = await ActivateVictimAsync().ConfigureAwait(false);
                Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            }
            await m_server.CloseSessionAsync(
                victimContext,
                victimHeader,
                true,
                RequestLifetime.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that successful username authentication clears prior failed attempts for that account.
        /// </summary>
        /// <exception cref="AssertionException"></exception>
        [Test]
        public async Task SuccessfulAuthenticationClearsFailedAttemptsAsync()
        {
            const string sessionName = nameof(SuccessfulAuthenticationClearsFailedAttemptsAsync);
            ArrayOf<EndpointDescription> endpoints = m_server.GetEndpoints();
            EndpointDescription endpoint = FindTcpEndpoint(endpoints);
            UserTokenPolicy userNamePolicy = endpoint.UserIdentityTokens.Find(
                policy => policy.TokenType == UserTokenType.UserName)
                ?? throw new AssertionException("The endpoint must advertise a Username token policy.");
            userNamePolicy.SecurityPolicyUri = SecurityPolicies.None;

            SecureChannelContext secureChannelContext = CreateSecureChannelContext(sessionName, endpoint);
            var requestHeader = new RequestHeader();

            CreateSessionResponse createResponse = await m_server.CreateSessionAsync(
                secureChannelContext,
                requestHeader,
                null,
                null,
                null,
                sessionName,
                default,
                default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize,
                RequestLifetime.None).ConfigureAwait(false);

            ServerFixtureUtils.ValidateResponse(createResponse.ResponseHeader);
            requestHeader.AuthenticationToken = createResponse.AuthenticationToken;

            var invalidToken = new UserNameIdentityToken
            {
                UserName = "user1",
                Password = System.Text.Encoding.UTF8.GetBytes("wrongpassword").ToByteString(),
                PolicyId = userNamePolicy.PolicyId
            };

            // Only successful authentication with a real (non-anonymous) identity
            // clears the failed authentication counter. Anonymous activations
            // intentionally do not reset the counter to prevent attackers from
            // interleaving anonymous logins to bypass the lockout.
            var validToken = new UserNameIdentityToken
            {
                UserName = "user1",
                Password = System.Text.Encoding.UTF8.GetBytes("password").ToByteString(),
                PolicyId = userNamePolicy.PolicyId
            };

            for (int i = 0; i < 3; i++)
            {
                ServiceResultException failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.ActivateSessionAsync(
                        secureChannelContext,
                        requestHeader,
                        createResponse.ServerSignature,
                        [],
                        [],
                        new ExtensionObject(invalidToken),
                        null,
                        RequestLifetime.None).ConfigureAwait(false));
                Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }

            ActivateSessionResponse activateResponse = await m_server.ActivateSessionAsync(
                secureChannelContext,
                requestHeader,
                createResponse.ServerSignature,
                [],
                [],
                new ExtensionObject(validToken),
                null,
                RequestLifetime.None).ConfigureAwait(false);

            ServerFixtureUtils.ValidateResponse(activateResponse.ResponseHeader);

            for (int i = 0; i < 4; i++)
            {
                ServiceResultException failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.ActivateSessionAsync(
                        secureChannelContext,
                        requestHeader,
                        createResponse.ServerSignature,
                        [],
                        [],
                        new ExtensionObject(invalidToken),
                        null,
                        RequestLifetime.None).ConfigureAwait(false));
                Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }

            activateResponse = await m_server.ActivateSessionAsync(
                secureChannelContext,
                requestHeader,
                createResponse.ServerSignature,
                [],
                [],
                new ExtensionObject(validToken),
                null,
                RequestLifetime.None).ConfigureAwait(false);

            ServerFixtureUtils.ValidateResponse(activateResponse.ResponseHeader);

            await m_server.CloseSessionAsync(
                secureChannelContext,
                requestHeader,
                true,
                RequestLifetime.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that disabling lockout permits valid authentication after failures exceed the normal threshold.
        /// </summary>
        /// <exception cref="AssertionException"></exception>
        [Test]
        public async Task ClientIsNotLockedOutWhenLockoutDisabledAsync()
        {
            // A server configured with MaxFailedAuthenticationAttempts <= 0 disables
            // the brute-force lockout entirely: a client may fail authentication more
            // than the normal threshold (5) and still authenticate afterwards. This
            // supports legitimate high-volume single-certificate clients (for example
            // the many-sessions load test) where transient connect failures must not
            // lock the shared certificate out.
            var fixture = new ServerFixture<StandardServer>(t => new ReferenceServer(t));
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            fixture.Config.ServerConfiguration!.MaxFailedAuthenticationAttempts = 0;
            fixture.Config.ServerConfiguration.UserTokenPolicies =
            [
                new UserTokenPolicy(UserTokenType.Anonymous),
                new UserTokenPolicy(UserTokenType.UserName)
            ];
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);

            try
            {
                const string sessionName = nameof(ClientIsNotLockedOutWhenLockoutDisabledAsync);
                ArrayOf<EndpointDescription> endpoints = server.GetEndpoints();
                EndpointDescription endpoint = FindTcpEndpoint(endpoints);
                UserTokenPolicy userNamePolicy = endpoint.UserIdentityTokens.Find(
                    policy => policy.TokenType == UserTokenType.UserName)
                    ?? throw new AssertionException("The endpoint must advertise a Username token policy.");
                userNamePolicy.SecurityPolicyUri = SecurityPolicies.None;

                SecureChannelContext secureChannelContext = CreateSecureChannelContext(sessionName, endpoint);
                var requestHeader = new RequestHeader();

                CreateSessionResponse createResponse = await server.CreateSessionAsync(
                    secureChannelContext,
                    requestHeader,
                    null,
                    null,
                    null,
                    sessionName,
                    default,
                    default,
                    ServerFixtureUtils.DefaultSessionTimeout,
                    ServerFixtureUtils.DefaultMaxResponseMessageSize,
                    RequestLifetime.None).ConfigureAwait(false);

                ServerFixtureUtils.ValidateResponse(createResponse.ResponseHeader);
                requestHeader.AuthenticationToken = createResponse.AuthenticationToken;

                var invalidToken = new UserNameIdentityToken
                {
                    UserName = "user1",
                    Password = System.Text.Encoding.UTF8.GetBytes("wrongpassword").ToByteString(),
                    PolicyId = userNamePolicy.PolicyId
                };

                var validToken = new UserNameIdentityToken
                {
                    UserName = "user1",
                    Password = System.Text.Encoding.UTF8.GetBytes("password").ToByteString(),
                    PolicyId = userNamePolicy.PolicyId
                };

                // Fail authentication well beyond the normal lockout threshold (5).
                for (int i = 0; i < 7; i++)
                {
                    try
                    {
                        await server.ActivateSessionAsync(
                            secureChannelContext,
                            requestHeader,
                            createResponse.ServerSignature,
                            [],
                            [],
                            new ExtensionObject(invalidToken),
                            null,
                            RequestLifetime.None).ConfigureAwait(false);
                    }
                    catch (ServiceResultException)
                    {
                    }
                }

                // With the lockout disabled a valid token still activates: it would be
                // rejected with BadUserAccessDenied if the client had been locked out.
                ActivateSessionResponse activateResponse = await server.ActivateSessionAsync(
                    secureChannelContext,
                    requestHeader,
                    createResponse.ServerSignature,
                    [],
                    [],
                    new ExtensionObject(validToken),
                    null,
                    RequestLifetime.None).ConfigureAwait(false);

                ServerFixtureUtils.ValidateResponse(activateResponse.ResponseHeader);

                await server.CloseSessionAsync(
                    secureChannelContext,
                    requestHeader,
                    true,
                    RequestLifetime.None).ConfigureAwait(false);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private static EndpointDescription FindTcpEndpoint(ArrayOf<EndpointDescription> endpoints)
        {
            EndpointDescription endpoint = endpoints.Find(e =>
                e.TransportProfileUri!.Equals(Profiles.UaTcpTransport, StringComparison.Ordinal) ||
                e.TransportProfileUri.Equals(Profiles.HttpsBinaryTransport, StringComparison.Ordinal))
                ?? throw new NotSupportedException("No supported transport profile found.");

            endpoint.SecurityMode = MessageSecurityMode.None;
            endpoint.SecurityPolicyUri = SecurityPolicies.None;
            return endpoint;
        }

        private static SecureChannelContext CreateSecureChannelContext(
            string sessionName,
            EndpointDescription endpoint,
            IPAddress? peerAddress = null)
        {
            return new SecureChannelContext(
                sessionName,
                endpoint,
                RequestEncoding.Binary,
                clientChannelCertificate: null,
                serverChannelCertificate: null,
                channelThumbprint: null,
                peerAddress: peerAddress);
        }

        private sealed class AuditReferenceServer : ReferenceServer
        {
            public AuditReferenceServer(ITelemetryContext telemetry)
                : base(telemetry)
            {
                Services
                    .AddComponent<ISessionManager>((server, configuration) =>
                        LockoutManager = new LockoutTestSessionManager(server, configuration))
                    .AddSingleton<IAuditEventSink>(Sink);
            }

            public ServiceAuditEnvelopeTests.CapturingAuditEventSink Sink { get; } = new();
            public LockoutTestSessionManager LockoutManager { get; private set; } = null!;
        }

        private sealed class LockoutTestSessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
            : SessionManager(server, configuration, new FakeTimeProvider(DateTimeOffset.UtcNow))
        {
            public bool PauseAuthentication { get; set; }


            public TaskCompletionSource<bool> AuthenticationPaused { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);


            public TaskCompletionSource<bool> ResumeAuthentication { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override async ValueTask<(
                IUserIdentity? Identity,
                IUserIdentity? EffectiveIdentity,
                ServiceResult? Error)> AuthenticateUserIdentityAsync(
                    ISession session,
                    IUserIdentityTokenHandler newIdentity,
                    UserTokenPolicy? userTokenPolicy,
                    EndpointDescription endpointDescription,
                    CancellationToken cancellationToken)
            {
                if (newIdentity.Token is UserNameIdentityToken { UserName: { } userName } &&
                    userName.StartsWith("invalid-", StringComparison.Ordinal))
                {
                    if (PauseAuthentication && userName == "invalid-paused")
                    {
                        AuthenticationPaused.TrySetResult(true);
                        await ResumeAuthentication.Task.ConfigureAwait(false);
                    }
                    return (null, null, new ServiceResult(StatusCodes.BadUserAccessDenied));
                }
                return await base.AuthenticateUserIdentityAsync(
                    session, newIdentity, userTokenPolicy, endpointDescription, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
