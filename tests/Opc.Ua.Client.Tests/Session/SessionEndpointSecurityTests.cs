// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Identity;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests
{
    /// <summary>
    /// The client never selects, opens or activates an endpoint whose security
    /// mode asks for message security while its security policy is None.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("Session")]
    [Category("Security")]
    public sealed class SessionEndpointSecurityTests
    {
        private const string kTcpUrl = "opc.tcp://localhost:4840";
        private const string kHttpsUrl = "https://localhost:4843";

        /// <summary>
        /// The client entry points that load the client certificate.
        /// </summary>
        public enum CertificateEntryPoint
        {
            DefaultFactory,
            ChannelManagerFactory,
            SessionWithChannelManager,
            ManagedSessionIdentityProvider,
            ReloadCertificate
        }

        [Test]
        public void SelectEndpointNeverReturnsMismatch(
            [Values(kTcpUrl, kHttpsUrl)] string url,
            [Values(MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode,
            [Values] bool useSecurity,
            [Values] bool withConfiguration)
        {
            EndpointDescription? selected = Select(
                url, useSecurity, withConfiguration, CreateEndpoint(url, mode, SecurityPolicies.None));

            Assert.That(selected, Is.Null);
        }

        [Test]
        public void SelectEndpointSkipsMismatchForUsableEndpoint([Values] bool withConfiguration)
        {
            EndpointDescription secured = CreateEndpoint(
                kTcpUrl, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256);
            EndpointDescription none = CreateEndpoint(kTcpUrl, MessageSecurityMode.None, SecurityPolicies.None);
            EndpointDescription mismatch = CreateEndpoint(
                kTcpUrl, MessageSecurityMode.SignAndEncrypt, SecurityPolicies.None);

            Assert.That(Select(kTcpUrl, true, withConfiguration, mismatch, none, secured), Is.SameAs(secured));
            Assert.That(Select(kTcpUrl, false, withConfiguration, mismatch, secured, none), Is.SameAs(none));
        }

        [Test]
        public void SelectEndpointKeepsTlsProtectedNoneEndpoint([Values] bool withConfiguration)
        {
            EndpointDescription none = CreateEndpoint(kHttpsUrl, MessageSecurityMode.None, SecurityPolicies.None);
            EndpointDescription mismatch = CreateEndpoint(
                kHttpsUrl, MessageSecurityMode.SignAndEncrypt, SecurityPolicies.None);

            Assert.That(Select(kHttpsUrl, true, withConfiguration, mismatch, none), Is.SameAs(none));
        }

        [Test]
        public async Task OpenRejectsMismatchBeforeCreateSessionAsync(
            [Values(kTcpUrl, kHttpsUrl)] string url,
            [Values(MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode,
            [Values(UserTokenType.Anonymous, UserTokenType.UserName, UserTokenType.IssuedToken)]
            UserTokenType tokenType,
            [Values] bool allowUnencrypted)
        {
            using SessionMock session = CreateSession(url, mode, allowUnencrypted);

            ServiceResultException exception = await OpenAsync(session, tokenType).ConfigureAwait(false);

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            Assert.That(exception.Message, Does.Contain("security policy other than None"));
            VerifyNothingSent(session);
        }

        /// <summary>
        /// The mismatch is reported as such for every spelling of the None
        /// policy, not as a missing certificate for an unknown policy.
        /// </summary>
        [Test]
        public async Task OpenRejectsEveryNonePolicyFormBeforeLoadingCertificateAsync(
            [Values(null, "", "None", SecurityPolicies.None)] string? policy,
            [Values(MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode)
        {
            using SessionMock session = CreateSession(kTcpUrl, mode, true);
            session.ConfiguredEndpoint.Description.SecurityPolicyUri = policy;

            ServiceResultException exception = await OpenAsync(session, UserTokenType.Anonymous)
                .ConfigureAwait(false);

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            Assert.That(exception.Message, Does.Contain("security policy other than None"));
            VerifyNothingSent(session);
        }

        [Test]
        public async Task ReconnectRejectsEveryNonePolicyFormBeforeLoadingCertificateAsync(
            [Values(null, "", "None", SecurityPolicies.None)] string? policy,
            [Values(MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode)
        {
            using SessionMock session = CreateSession(kTcpUrl, mode, true);
            session.ConfiguredEndpoint.Description.SecurityPolicyUri = policy;
            session.SetConnected();

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await session.ReconnectAsync(null, null, CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            Assert.That(exception.Message, Does.Contain("security policy other than None"));
            VerifyNothingSent(session);
        }

        /// <summary>
        /// Every entry that loads the client certificate itself rejects the
        /// mismatch first. No certificate is configured here, so a later check
        /// would surface as BadConfigurationError.
        /// </summary>
        [Test]
        public async Task CertificateLoadingEntriesRejectEveryNonePolicyFormAsync(
            [Values] CertificateEntryPoint entryPoint,
            [Values(null, "", "None", SecurityPolicies.None)] string? policy)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var configuration = new ApplicationConfiguration(telemetry)
            {
                ClientConfiguration = new ClientConfiguration()
            };
            EndpointDescription description = CreateEndpoint(
                kTcpUrl, MessageSecurityMode.SignAndEncrypt, SecurityPolicies.None);
            description.SecurityPolicyUri = policy;
            var endpoint = new ConfiguredEndpoint(null!, description);
            var manager = new Mock<IClientChannelManager>(MockBehavior.Strict);
            using SessionMock session = CreateSession(kTcpUrl, MessageSecurityMode.SignAndEncrypt, true);
            session.ConfiguredEndpoint.Description.SecurityPolicyUri = policy;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            CancellationToken ct = timeout.Token;

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                () => entryPoint switch
                {
                    CertificateEntryPoint.DefaultFactory => new DefaultSessionFactory(telemetry)
                        .CreateChannelAsync(configuration, null, endpoint, false, false, ct),
                    CertificateEntryPoint.ChannelManagerFactory =>
                        new ChannelManagerSessionFactory(manager.Object, telemetry)
                            .CreateChannelAsync(configuration, null, endpoint, false, false, ct),
                    CertificateEntryPoint.SessionWithChannelManager => Session.CreateAsync(
                        manager.Object, configuration, endpoint, updateBeforeConnect: false, ct: ct),
                    CertificateEntryPoint.ManagedSessionIdentityProvider => Client.ManagedSession.CreateAsync(
                        configuration,
                        endpoint,
                        new DefaultSessionFactory(telemetry),
                        reconnectPolicy: new ReconnectPolicy { MaxRetries = 1, InitialDelay = TimeSpan.Zero },
                        identityProvider: new Mock<IClientIdentityProvider>().Object,
                        updateBeforeConnect: false,
                        ct: ct),
                    _ => session.ReloadInstanceCertificateAsync(ct)
                }).ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            Assert.That(exception.Message, Does.Contain("security policy other than None"));
            VerifyNothingSent(session);
        }

        [Test]
        public async Task UpdateSessionRejectsMismatchBeforeActivationAsync(
            [Values(UserTokenType.Anonymous, UserTokenType.UserName, UserTokenType.IssuedToken)]
            UserTokenType tokenType)
        {
            using SessionMock session = CreateSession(kHttpsUrl, MessageSecurityMode.SignAndEncrypt, true);
            session.SetConnected();

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await session.UpdateSessionAsync(
                    CreateIdentity(tokenType), default, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            VerifyNothingSent(session);
        }

        /// <summary>
        /// TLS is not message security: an HTTPS endpoint with None/None needs
        /// the same opt-in for a plain password as any other None endpoint.
        /// </summary>
        [TestCase(kTcpUrl)]
        [TestCase(kHttpsUrl)]
        public async Task NoneEndpointNeedsOptInForPlainPasswordAsync(string url)
        {
            using SessionMock session = CreateSession(url, MessageSecurityMode.None, false);

            ServiceResultException exception = await OpenAsync(session, UserTokenType.UserName)
                .ConfigureAwait(false);

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            Assert.That(
                exception.Message,
                Does.Contain(nameof(SecurityConfiguration.AllowUnencryptedUserNameTokens)));
            VerifyNothingSent(session);
        }

        [TestCase(kTcpUrl, UserTokenType.Anonymous, false)]
        [TestCase(kHttpsUrl, UserTokenType.Anonymous, false)]
        [TestCase(kTcpUrl, UserTokenType.UserName, true)]
        [TestCase(kHttpsUrl, UserTokenType.UserName, true)]
        public async Task NoneEndpointStillCreatesSessionAsync(
            string url,
            UserTokenType tokenType,
            bool allowUnencrypted)
        {
            using SessionMock session = CreateSession(url, MessageSecurityMode.None, allowUnencrypted);

            ServiceResultException exception = await OpenAsync(session, tokenType).ConfigureAwait(false);

            // the fake server refuses CreateSession, which proves that it was sent.
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadTooManySessions));
        }

        private static async Task<ServiceResultException> OpenAsync(SessionMock session, UserTokenType tokenType)
        {
            return (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await session.OpenAsync(
                    "endpoint-security",
                    60000,
                    CreateIdentity(tokenType),
                    default,
                    false,
                    false,
                    CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false))!;
        }

        private static void VerifyNothingSent(SessionMock session)
        {
            session.Channel.Verify(channel => channel.SendRequestAsync(
                It.IsAny<IServiceRequest>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        private static SessionMock CreateSession(string url, MessageSecurityMode mode, bool allowUnencrypted)
        {
            // created unsecured, so that the fixture needs no application certificate.
            SessionMock session = SessionMock.Create(
                CreateEndpoint(url, MessageSecurityMode.None, SecurityPolicies.None));
            session.ConfiguredEndpoint.Description.SecurityMode = mode;
            session.ApplicationConfiguration.SecurityConfiguration.AllowUnencryptedUserNameTokens = allowUnencrypted;
            session.Channel
                .Setup(channel => channel.SendRequestAsync(
                    It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Throws(new ServiceResultException(StatusCodes.BadTooManySessions));
            return session;
        }

        private static UserIdentity CreateIdentity(UserTokenType tokenType)
        {
            return tokenType switch
            {
                UserTokenType.UserName => new UserIdentity("user", "password"u8) { PolicyId = "user" },
                UserTokenType.IssuedToken =>
                    new UserIdentity([1], Profiles.JwtUserToken) { PolicyId = "issued" },
                _ => new UserIdentity()
            };
        }

        private static EndpointDescription? Select(
            string url,
            bool useSecurity,
            bool withConfiguration,
            params EndpointDescription[] endpoints)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            return CoreClientUtils.SelectEndpoint(
                withConfiguration ? new ApplicationConfiguration(telemetry) : null!,
                new Uri(url),
                endpoints,
                useSecurity,
                telemetry);
        }

        private static EndpointDescription CreateEndpoint(string url, MessageSecurityMode mode, string policy)
        {
            return new EndpointDescription
            {
                EndpointUrl = url,
                SecurityMode = mode,
                SecurityPolicyUri = policy,
                UserIdentityTokens =
                [
                    new UserTokenPolicy { PolicyId = "anonymous", TokenType = UserTokenType.Anonymous },
                    new UserTokenPolicy
                    {
                        PolicyId = "user",
                        TokenType = UserTokenType.UserName,
                        SecurityPolicyUri = SecurityPolicies.None
                    },
                    new UserTokenPolicy
                    {
                        PolicyId = "issued",
                        TokenType = UserTokenType.IssuedToken,
                        IssuedTokenType = Profiles.JwtUserToken,
                        SecurityPolicyUri = SecurityPolicies.None
                    }
                ]
            };
        }
    }
}
