// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Identity;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// A Session-less request resolves its identity the way ActivateSession
    /// does: through the identity registry. Each test drives both paths with
    /// the same token.
    /// </summary>
    [TestFixture]
    [Category("Session")]
    [Parallelizable]
    public class SessionlessIdentityOrderTests
    {
        private const string kAcceptedToken = "accepted.jwt.token";
        private const string kRejectedToken = "rejected.jwt.token";
        private const string kForeignToken = "foreign.jwt.token";

        private Mock<IServerInternal> m_serverMock = null!;
        private ApplicationConfiguration m_config = null!;
        private IUserIdentity m_registryIdentity = null!;
        private int m_registryCalls;

        [SetUp]
        public void SetUp()
        {
            m_serverMock = new Mock<IServerInternal>().WithServerDefaults();
            m_serverMock.Setup(s => s.Telemetry).Returns(NUnitTelemetryContext.Create());
            m_serverMock.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
            m_serverMock.Setup(s => s.IdentityRegistry).Returns(new ServerIdentityRegistry());
            m_config = new ApplicationConfiguration
            {
                ServerConfiguration = new ServerConfiguration
                {
                    MinSessionTimeout = 1000,
                    MaxSessionTimeout = 3_600_000,
                    MaxSessionCount = 100,
                    MaxRequestAge = 60_000,
                    MaxBrowseContinuationPoints = 10,
                    MaxHistoryContinuationPoints = 10,
                    HttpsMutualTls = false
                }
            };
            m_registryIdentity = CreateUserNameIdentity("registry-user");
            m_registryCalls = 0;
        }

        [Test]
        public async Task TheRegistryAloneDecidesBothPathsAsync()
        {
            UseJwtAuthenticator();
            using var manager = new ProbeSessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };

            Assert.That(
                (await ActivateAsync(manager, kAcceptedToken).ConfigureAwait(false)).Identity,
                Is.SameAs(m_registryIdentity));
            Assert.That(
                (await SessionlessAsync(manager, kAcceptedToken).ConfigureAwait(false)).UserIdentity,
                Is.SameAs(m_registryIdentity));

            Assert.That(
                (await ActivateAsync(manager, kRejectedToken).ConfigureAwait(false)).Error!.StatusCode,
                Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(
                (await SessionlessErrorAsync(manager, kRejectedToken).ConfigureAwait(false)).StatusCode,
                Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        [Test]
        public async Task OptionsThatRefuseAccessTokensKeepThemFromTheRegistryAsync()
        {
            UseJwtAuthenticator();
            using var manager = new ProbeSessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AcceptAccessTokens = false }
            };

            Assert.That(
                (await SessionlessErrorAsync(manager, kAcceptedToken).ConfigureAwait(false)).StatusCode,
                Is.EqualTo(StatusCodes.BadSessionIdInvalid));
            Assert.That(m_registryCalls, Is.Zero);
        }

        private static ValueTask<(IUserIdentity? Identity, IUserIdentity? EffectiveIdentity, ServiceResult? Error)>
            ActivateAsync(ProbeSessionManager manager, string token)
        {
            var session = new Mock<ISession>();
            session.Setup(s => s.ClientCertificate).Returns((Security.Certificates.Certificate)null!);
            return manager.AuthenticateAsync(
                session.Object,
                new IssuedIdentityTokenHandler(Profiles.JwtUserToken, Encoding.UTF8.GetBytes(token)),
                new UserTokenPolicy
                {
                    TokenType = UserTokenType.IssuedToken,
                    IssuedTokenType = Profiles.JwtUserToken
                },
                CreateChannel().EndpointDescription!);
        }

        private static ValueTask<OperationContext> SessionlessAsync(
            SessionManager manager,
            string token,
            SecureChannelContext? channel = null)
        {
            return ValidateAsync(manager, channel ?? CreateChannel(), new NodeId(token, 0));
        }

        private static async Task<ServiceResultException> SessionlessErrorAsync(SessionManager manager, string token)
        {
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await SessionlessAsync(manager, token).ConfigureAwait(false));
            return error!;
        }

        private static ValueTask<OperationContext> ValidateAsync(
            SessionManager manager,
            SecureChannelContext channel,
            NodeId authenticationToken)
        {
            return manager.ValidateRequestAsync(
                new RequestHeader { AuthenticationToken = authenticationToken },
                channel,
                RequestType.Read,
                RequestLifetime.None);
        }

        private static SecureChannelContext CreateChannel(
            string endpointUrl = "https://localhost:4843/",
            MessageSecurityMode securityMode = MessageSecurityMode.None)
        {
            var endpoint = new EndpointDescription
            {
                EndpointUrl = endpointUrl,
                SecurityMode = securityMode,
                SecurityPolicyUri = securityMode == MessageSecurityMode.None
                    ? SecurityPolicies.None
                    : SecurityPolicies.Basic256Sha256,
                UserIdentityTokens =
                [
                    new UserTokenPolicy(UserTokenType.Anonymous),
                    new UserTokenPolicy(UserTokenType.IssuedToken) { IssuedTokenType = Profiles.JwtUserToken }
                ]
            };
            return new SecureChannelContext("channel", endpoint, RequestEncoding.Json);
        }

        private static IUserIdentity CreateUserNameIdentity(string userName)
        {
            var identity = new Mock<IUserIdentity>();
            identity.Setup(i => i.TokenType).Returns(UserTokenType.UserName);
            identity.Setup(i => i.DisplayName).Returns(userName);
            identity.Setup(i => i.GrantedRoleIds).Returns([]);
            return identity.Object;
        }

        /// <summary>
        /// Accepts <see cref="kAcceptedToken"/>, rejects
        /// <see cref="kRejectedToken"/> and declines every other token.
        /// </summary>
        private void UseJwtAuthenticator()
        {
            var authenticator = new Mock<IUserTokenAuthenticator>();
            authenticator.Setup(a => a.TokenType).Returns(UserTokenType.IssuedToken);
            authenticator.Setup(a => a.IssuedTokenProfileUri).Returns(Profiles.JwtUserToken);
            authenticator
                .Setup(a => a.AuthenticateAsync(It.IsAny<AuthenticationContext>(), It.IsAny<CancellationToken>()))
                .Returns<AuthenticationContext, CancellationToken>((ctx, _) =>
                {
                    Interlocked.Increment(ref m_registryCalls);
                    string token = ctx.TokenHandler is IssuedIdentityTokenHandler jwt
                        ? Encoding.UTF8.GetString(jwt.DecryptedTokenData!)
                        : string.Empty;
                    AuthenticationResult result = token switch
                    {
                        kAcceptedToken => AuthenticationResult.Accept(m_registryIdentity),
                        kRejectedToken => AuthenticationResult.Reject(new ServiceResult(StatusCodes.BadUserAccessDenied)),
                        _ => AuthenticationResult.NotHandled
                    };
                    return new ValueTask<AuthenticationResult>(result);
                });
            m_serverMock.Setup(s => s.IdentityRegistry).Returns(new ServerIdentityRegistry(authenticator.Object));
        }

        private sealed class ProbeSessionManager : SessionManager
        {
            public ProbeSessionManager(IServerInternal server, ApplicationConfiguration configuration)
                : base(server, configuration)
            {
            }

            public ValueTask<(IUserIdentity? Identity, IUserIdentity? EffectiveIdentity, ServiceResult? Error)>
                AuthenticateAsync(
                    ISession session,
                    IUserIdentityTokenHandler token,
                    UserTokenPolicy policy,
                    EndpointDescription endpoint)
            {
                return AuthenticateUserIdentityAsync(session, token, policy, endpoint, CancellationToken.None);
            }
        }
    }
}
