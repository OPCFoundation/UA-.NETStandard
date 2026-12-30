// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
#if NET8_0_OR_GREATER
using System.Security.Claims;
#endif
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
#if NET8_0_OR_GREATER
using Opc.Ua.Bindings.WebApi;
#endif
using Opc.Ua.Identity;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Session-less Service invocation (OPC 10000-4 §6.3) in
    /// <see cref="SessionManager.ValidateRequestAsync"/> and its wiring
    /// through <see cref="SessionlessInvocationOptions"/>.
    /// </summary>
    [TestFixture]
    [Category("Session")]
    [Parallelizable]
    public class SessionlessInvocationTests
    {
        private const string kGoodAccessToken = "good.jwt.token";
        private static readonly string[] s_engineerRoles = ["Engineer"];
#if NET8_0_OR_GREATER
        private static readonly string[] s_wssScopes = ["browse", "read"];
#endif
        private static readonly byte[] s_clientCertificate = [1, 2, 3, 4];

        private Mock<IServerInternal> m_serverMock = null!;
        private ITelemetryContext m_telemetry = null!;
        private ApplicationConfiguration m_config = null!;

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_serverMock = new Mock<IServerInternal>();
            m_serverMock.Setup(s => s.Telemetry).Returns(m_telemetry);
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
        }

        [Test]
        public async Task SessionlessRequestIsUnsupportedUnlessEnabled()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, CreateHttpsChannel(), NodeId.Null).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadServiceUnsupported));
        }

        [Test]
        public async Task AnUnknownSessionTokenStaysBadSessionIdInvalid(
            [Values] bool sessionlessEnabled)
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config);
            if (sessionlessEnabled)
            {
                manager.SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true };
            }

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, CreateHttpsChannel(), new NodeId(4711u)).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
        }

        [TestCase(RequestType.CreateSubscription)]
        [TestCase(RequestType.Publish)]
        [TestCase(RequestType.CreateMonitoredItems)]
        [TestCase(RequestType.RegisterNodes)]
        [TestCase(RequestType.UnregisterNodes)]
        [TestCase(RequestType.CloseSession)]
        [TestCase(RequestType.Cancel)]
        public async Task ServicesOutsideTheSessionlessSetStillNeedASession(RequestType requestType)
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, CreateHttpsChannel(), NodeId.Null, requestType)
                    .ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
        }

        [Test]
        public async Task TheServiceSetLimitAppliesBeforeAValidateSessionLessRequestHandler()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config);
            int calls = 0;
            manager.ValidateSessionLessRequest += (_, args) =>
            {
                calls++;
                args.Identity = new UserIdentity();
            };

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(
                    manager,
                    CreateHttpsChannel(),
                    NodeId.Null,
                    RequestType.CreateSubscription).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
            Assert.That(calls, Is.Zero);
        }

        [Test]
        public async Task AValidateSessionLessRequestHandlerDecidesARequestWithoutAccessTokenBeforeTheOptionsAsync()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };
            IUserIdentity handlerIdentity = CreateUserNameIdentity("handler-user");
            manager.ValidateSessionLessRequest += (_, args) => args.Identity = handlerIdentity;

            OperationContext context = await ValidateAsync(manager, CreateHttpsChannel(), NodeId.Null)
                .ConfigureAwait(false);

            Assert.That(context.UserIdentity, Is.SameAs(handlerIdentity));
        }

        [Test]
        public async Task SessionlessRequestWithoutIdentityIsRejectedUnlessAnonymousIsAllowedAsync()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, CreateHttpsChannel(), NodeId.Null).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenInvalid));

            manager.SessionlessInvocation.AllowAnonymous = true;
            OperationContext context = await ValidateAsync(manager, CreateHttpsChannel(), NodeId.Null)
                .ConfigureAwait(false);

            Assert.That(context.UserIdentity.TokenType, Is.EqualTo(UserTokenType.Anonymous));
            Assert.That(context.Session, Is.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task SessionlessReadUsesTheValidatedWssIdentityAndMapsItsRolesAsync(bool allowAnonymous)
        {
            using RoleManager roleManager = CreateEngineerRoleManager();
            m_serverMock.Setup(s => s.RoleManager).Returns(roleManager);
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = allowAnonymous }
            };
            SecureChannelContext channel = CreateWssChannel(new ClaimsTestIdentity(roles: s_engineerRoles));

            OperationContext context = await ValidateAsync(manager, channel, NodeId.Null).ConfigureAwait(false);

            Assert.That(context.Session, Is.Null);
            Assert.That(context.UserIdentity.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_Engineer), Is.True);
            Assert.That(
                context.UserIdentity.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_AuthenticatedUser), Is.True);
        }

#if NET8_0_OR_GREATER
        [TestCase("roles", "Engineer", "plant", true, true)]
        [TestCase(ClaimTypes.Role, "Engineer", "other", true, false)]
        [TestCase("roles", "Junior Engineer", "plant", false, true)]
        public async Task DefaultWssMapperPreservesClaimsThroughSessionlessRoleMappingAsync(
            string roleClaim, string role, string group, bool engineer, bool operatorRole)
        {
            const string issuer = "https://issuer.example";
            var request = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                User = new ClaimsPrincipal(
                [
                    new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, "member", ClaimValueTypes.String, issuer),
                        new Claim("scope", "browse read", ClaimValueTypes.String, issuer),
                        new Claim(roleClaim, role, ClaimValueTypes.String, issuer),
                        new Claim("groups", group, ClaimValueTypes.String, issuer)
                    ], "Bearer"),
                    new ClaimsIdentity([new Claim("roles", "Engineer"), new Claim("groups", "plant")])
                ])
            };
            request.Request.Headers.Authorization = $"Bearer {kGoodAccessToken}";
            request.Features.Set(new ValidatedWssBearerToken(DateTimeOffset.UtcNow.AddMinutes(5)));
            IUserIdentity? identity = DefaultSessionlessIdentityProvider.Instance.Resolve(request);
            Assert.That(identity, Is.Not.Null);
            using var roleManager = new RoleManager();
            Assert.That(ServiceResult.IsGood(roleManager.AddIdentity(
                ObjectIds.WellKnownRole_Engineer,
                new IdentityMappingRuleType
                {
                    CriteriaType = IdentityCriteriaType.Role,
                    Criteria = $"{issuer}/Engineer"
                })), Is.True);
            Assert.That(ServiceResult.IsGood(roleManager.AddIdentity(
                ObjectIds.WellKnownRole_Operator,
                new IdentityMappingRuleType { CriteriaType = IdentityCriteriaType.GroupId, Criteria = "plant" })),
                Is.True);
            m_serverMock.Setup(s => s.RoleManager).Returns(roleManager);
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };

            OperationContext context = await ValidateAsync(manager, CreateWssChannel(identity!), NodeId.Null)
                .ConfigureAwait(false);

            IUserIdentity user = context.UserIdentity;
            Assert.That(user, Is.InstanceOf<RoleBasedIdentity>());
            Assert.That(context.ClientUserId, Is.EqualTo(issuer + "member"));
            Assert.That(user.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_Engineer), Is.EqualTo(engineer));
            Assert.That(user.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_Operator), Is.EqualTo(operatorRole));
            Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(user), Is.EqualTo("member"));
            Assert.That(JwtClaimSessionlessIdentityProvider.GetScopes(user), Is.EqualTo(s_wssScopes));
            Assert.That(JwtClaimSessionlessIdentityProvider.GetRoles(user), Is.EqualTo(new[] { role }));
        }
#endif

        [Test]
        public async Task SessionlessReadRechecksWrappedWssIdentityExpiryAsync()
        {
            var clock = new FakeTimeProvider();
            var mapped = new Mock<IUserIdentity>();
            mapped.As<IIdentityExpiration>().SetupGet(i => i.ExpiresAt)
                .Returns(clock.GetUtcNow().UtcDateTime.AddMinutes(1));
            mapped.SetupGet(i => i.TokenType).Returns(UserTokenType.IssuedToken);
            var identity = new RoleBasedIdentity(mapped.Object, [Role.Operator], new NamespaceTable());
            using var manager = new SessionManager(m_serverMock.Object, m_config, clock)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };
            SecureChannelContext channel = CreateWssChannel(identity);
            OperationContext first = await ValidateAsync(manager, channel, NodeId.Null).ConfigureAwait(false);
            Assert.That(first.UserIdentity, Is.SameAs(identity));

            clock.Advance(TimeSpan.FromMinutes(1));
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, channel, NodeId.Null).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenInvalid));
        }

        [Test]
        public async Task ExplicitRequestTokenOverridesTheWssDefaultAndMustValidateAsync()
        {
            IUserIdentity requestIdentity = CreateUserNameIdentity("request-user");
            UseJwtAuthenticator(requestIdentity);
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };
            SecureChannelContext channel = CreateWssChannel(CreateUserNameIdentity("channel-user"));

            OperationContext context = await ValidateAsync(manager, channel, new NodeId(kGoodAccessToken, 0))
                .ConfigureAwait(false);
            Assert.That(context.UserIdentity, Is.SameAs(requestIdentity));
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, channel, new NodeId("invalid", 0)).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenRejected));
        }

        [Test]
        public async Task WssDefaultDoesNotEnableSessionlessInvocationOrOverrideDisabledTokensAsync()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config);
            SecureChannelContext channel = CreateWssChannel(CreateUserNameIdentity("channel-user"));
            ServiceResultException? disabled = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, channel, NodeId.Null).ConfigureAwait(false));
            Assert.That(disabled!.StatusCode, Is.EqualTo(StatusCodes.BadServiceUnsupported));

            manager.SessionlessInvocation = new SessionlessInvocationOptions
            {
                AcceptAccessTokens = false,
                AllowAnonymous = true
            };
            ServiceResultException? rejected = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, channel, NodeId.Null).ConfigureAwait(false));
            Assert.That(rejected!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenRejected));
        }

        [Test]
        public async Task OrdinaryUpstreamIdentityDoesNotSupplyASessionlessBearerDefaultAsync()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };
            SecureChannelContext channel = CreateHttpsChannel();
            channel.UpstreamIdentity = CreateUserNameIdentity("upstream-user");

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, channel, NodeId.Null).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenInvalid));
        }

        /// <summary>
        /// Part 4 7.14: an endpoint accepts only the token types it lists, so an
        /// empty list admits no anonymous Session-less request.
        /// </summary>
        [Test]
        public async Task AnAnonymousRequestOnAnEndpointWithoutTokenPoliciesIsRejectedAsync()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, CreateHttpsChannel(userTokenTypes: []), NodeId.Null)
                    .ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenRejected));
        }

        [Test]
        public async Task AnAnonymousRequestOnASecureChannelNeedsTheClientCertificateOfTheChannelAsync(
            [Values(MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode securityMode)
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(manager, CreateTcpChannel(securityMode), NodeId.Null)
                    .ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));

            // the SecureChannel of opc.tcp carries the certificate it authenticated.
            OperationContext context = await ValidateAsync(
                manager,
                CreateTcpChannel(securityMode, s_clientCertificate),
                NodeId.Null).ConfigureAwait(false);
            Assert.That(context.UserIdentity.TokenType, Is.EqualTo(UserTokenType.Anonymous));
        }

        [Test]
        public async Task AnAnonymousRequestOnAnUnsecuredTcpEndpointNeedsNoClientCertificateAsync()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };

            OperationContext context = await ValidateAsync(
                manager,
                CreateTcpChannel(MessageSecurityMode.None),
                NodeId.Null).ConfigureAwait(false);

            Assert.That(context.UserIdentity.TokenType, Is.EqualTo(UserTokenType.Anonymous));
        }

        [Test]
        public async Task AnAnonymousRequestOverHttpsWithMutualTlsNeedsTheTlsClientCertificateAsync(
            [Values] bool secureEndpoint)
        {
            m_config.ServerConfiguration!.HttpsMutualTls = true;
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(
                    manager,
                    CreateHttpsChannel(secureEndpoint),
                    NodeId.Null).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));

            OperationContext context = await ValidateAsync(
                manager,
                CreateHttpsChannel(secureEndpoint, s_clientCertificate),
                NodeId.Null).ConfigureAwait(false);
            Assert.That(context.UserIdentity.TokenType, Is.EqualTo(UserTokenType.Anonymous));
        }

        [Test]
        public async Task AnAnonymousRequestOverHttpsWithoutMutualTlsNeedsNoCertificateOnAnUnsecuredEndpointAsync()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };

            OperationContext context = await ValidateAsync(manager, CreateHttpsChannel(), NodeId.Null)
                .ConfigureAwait(false);
            Assert.That(context.UserIdentity.TokenType, Is.EqualTo(UserTokenType.Anonymous));

            // an endpoint that uses security asks for the certificate whatever the HTTPS setting.
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(
                    manager,
                    CreateHttpsChannel(secureEndpoint: true),
                    NodeId.Null).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        [Test]
        public async Task AnAnonymousRequestNeedsAnAnonymousUserTokenPolicyOfTheEndpointAsync()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };

            // an endpoint without user token policies does not restrict.
            OperationContext context = await ValidateAsync(manager, CreateHttpsChannel(), NodeId.Null)
                .ConfigureAwait(false);
            Assert.That(context.UserIdentity.TokenType, Is.EqualTo(UserTokenType.Anonymous));

            context = await ValidateAsync(
                manager,
                CreateHttpsChannel(userTokenTypes: [UserTokenType.UserName, UserTokenType.Anonymous]),
                NodeId.Null).ConfigureAwait(false);
            Assert.That(context.UserIdentity.TokenType, Is.EqualTo(UserTokenType.Anonymous));

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(
                    manager,
                    CreateHttpsChannel(userTokenTypes: [UserTokenType.UserName, UserTokenType.IssuedToken]),
                    NodeId.Null).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenRejected));
        }

        [Test]
        public async Task AnAnonymousRequestOnAnUnknownEndpointIsRejected()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(
                    manager,
                    new SecureChannelContext("unknown", endpointDescription: null, RequestEncoding.Binary),
                    NodeId.Null).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));
        }

        [Test]
        public async Task AnAccessTokenAndAHandlerNeedNoClientCertificateAsync()
        {
            m_config.ServerConfiguration!.HttpsMutualTls = true;
            IUserIdentity issued = CreateUserNameIdentity("token-user");
            UseJwtAuthenticator(issued);
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };

            OperationContext context = await ValidateAsync(
                manager,
                CreateHttpsChannel(secureEndpoint: true),
                new NodeId(kGoodAccessToken, 0)).ConfigureAwait(false);
            Assert.That(context.UserIdentity, Is.SameAs(issued));

            // a handler decides on its own.
            IUserIdentity handlerIdentity = CreateUserNameIdentity("handler-user");
            manager.ValidateSessionLessRequest += (_, args) => args.Identity = handlerIdentity;
            context = await ValidateAsync(manager, CreateHttpsChannel(secureEndpoint: true), NodeId.Null)
                .ConfigureAwait(false);
            Assert.That(context.UserIdentity, Is.SameAs(handlerIdentity));
        }

        [Test]
        public async Task SessionlessAccessTokenIsValidatedByTheIdentityRegistryAsync()
        {
            IUserIdentity issued = CreateUserNameIdentity("token-user");
            UseJwtAuthenticator(issued);
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };

            OperationContext context = await ValidateAsync(
                manager,
                CreateHttpsChannel(),
                new NodeId(kGoodAccessToken, 0)).ConfigureAwait(false);
            Assert.That(context.UserIdentity, Is.SameAs(issued));

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(
                    manager,
                    CreateHttpsChannel(),
                    new NodeId("forged.jwt.token", 0)).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenRejected));
        }

        [Test]
        public async Task SessionlessAccessTokenReceivesTheRolesMappedFromItsClaimsAsync()
        {
            using RoleManager roleManager = CreateEngineerRoleManager();
            m_serverMock.Setup(s => s.RoleManager).Returns(roleManager);
            UseJwtAuthenticator(new ClaimsTestIdentity(roles: s_engineerRoles));
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };

            OperationContext context = await ValidateAsync(
                manager,
                CreateHttpsChannel(),
                new NodeId(kGoodAccessToken, 0)).ConfigureAwait(false);

            Assert.That(context.Session, Is.Null);
            Assert.That(context.UserIdentity.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_Engineer), Is.True);
            Assert.That(context.UserIdentity.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_AuthenticatedUser), Is.True);
        }

        [Test]
        public async Task SessionlessAccessTokenWithoutTheMappedClaimIsNotGrantedTheRoleAsync()
        {
            using RoleManager roleManager = CreateEngineerRoleManager();
            m_serverMock.Setup(s => s.RoleManager).Returns(roleManager);
            UseJwtAuthenticator(new ClaimsTestIdentity(roles: ["Operator"]));
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };

            OperationContext context = await ValidateAsync(
                manager,
                CreateHttpsChannel(),
                new NodeId(kGoodAccessToken, 0)).ConfigureAwait(false);

            Assert.That(context.UserIdentity.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_Engineer), Is.False);
            Assert.That(context.UserIdentity.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_AuthenticatedUser), Is.True);
        }

        [Test]
        public async Task AnAnonymousSessionlessRequestIsGrantedTheAnonymousRoleOnlyAsync()
        {
            using var roleManager = new RoleManager();
            m_serverMock.Setup(s => s.RoleManager).Returns(roleManager);
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true }
            };

            OperationContext context = await ValidateAsync(manager, CreateHttpsChannel(), NodeId.Null)
                .ConfigureAwait(false);

            Assert.That(context.UserIdentity.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_Anonymous), Is.True);
            Assert.That(context.UserIdentity.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_AuthenticatedUser), Is.False);
        }

        [Test]
        public async Task TheIdentityOfAValidateSessionLessRequestHandlerReceivesTheMappedRolesAsync()
        {
            using RoleManager roleManager = CreateEngineerRoleManager();
            m_serverMock.Setup(s => s.RoleManager).Returns(roleManager);
            using var manager = new SessionManager(m_serverMock.Object, m_config);
            manager.ValidateSessionLessRequest += (_, args) =>
                args.Identity = new ClaimsTestIdentity(roles: s_engineerRoles);

            OperationContext context = await ValidateAsync(manager, CreateHttpsChannel(), NodeId.Null)
                .ConfigureAwait(false);

            Assert.That(context.UserIdentity.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_Engineer), Is.True);
            Assert.That(context.UserIdentity.GrantedRoleIds.Contains(ObjectIds.WellKnownRole_AuthenticatedUser), Is.True);
        }

        [Test]
        public async Task AValidateSessionLessRequestHandlerThatSetsNoIdentityKeepsNoIdentityAsync()
        {
            using RoleManager roleManager = CreateEngineerRoleManager();
            m_serverMock.Setup(s => s.RoleManager).Returns(roleManager);
            using var manager = new SessionManager(m_serverMock.Object, m_config);
            manager.ValidateSessionLessRequest += (_, _) => { };

            OperationContext context = await ValidateAsync(manager, CreateHttpsChannel(), NodeId.Null)
                .ConfigureAwait(false);

            Assert.That(context.UserIdentity, Is.Null);
        }

        [Test]
        public async Task AnAccessTokenNoAuthenticatorHandlesIsRejected()
        {
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(
                    manager,
                    CreateHttpsChannel(),
                    new NodeId(kGoodAccessToken, 0)).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenRejected));
        }

        [TestCase(MessageSecurityMode.None)]
        [TestCase(MessageSecurityMode.Sign)]
        public async Task SessionlessAccessTokenRequiresAnEncryptedChannel(MessageSecurityMode securityMode)
        {
            UseJwtAuthenticator(CreateUserNameIdentity("token-user"));
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(
                    manager,
                    CreateTcpChannel(securityMode),
                    new NodeId(kGoodAccessToken, 0)).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));
        }

        [Test]
        public async Task SessionlessAccessTokenIsAcceptedOverSignAndEncryptAsync()
        {
            IUserIdentity issued = CreateUserNameIdentity("token-user");
            UseJwtAuthenticator(issued);
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions()
            };

            OperationContext context = await ValidateAsync(
                manager,
                CreateTcpChannel(MessageSecurityMode.SignAndEncrypt),
                new NodeId(kGoodAccessToken, 0)).ConfigureAwait(false);

            Assert.That(context.UserIdentity, Is.SameAs(issued));
        }

        [Test]
        public async Task AccessTokensCanBeDisabled()
        {
            UseJwtAuthenticator(CreateUserNameIdentity("token-user"));
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = new SessionlessInvocationOptions { AcceptAccessTokens = false }
            };

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ValidateAsync(
                    manager,
                    CreateHttpsChannel(),
                    new NodeId(kGoodAccessToken, 0)).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
        }

        [TestCase(RequestType.Browse, true)]
        [TestCase(RequestType.BrowseNext, true)]
        [TestCase(RequestType.TranslateBrowsePathsToNodeIds, true)]
        [TestCase(RequestType.Read, true)]
        [TestCase(RequestType.HistoryRead, true)]
        [TestCase(RequestType.Write, true)]
        [TestCase(RequestType.HistoryUpdate, true)]
        [TestCase(RequestType.Call, true)]
        [TestCase(RequestType.AddNodes, true)]
        [TestCase(RequestType.AddReferences, true)]
        [TestCase(RequestType.DeleteNodes, true)]
        [TestCase(RequestType.DeleteReferences, true)]
        [TestCase(RequestType.QueryFirst, true)]
        [TestCase(RequestType.QueryNext, true)]
        [TestCase(RequestType.RegisterNodes, false)]
        [TestCase(RequestType.UnregisterNodes, false)]
        [TestCase(RequestType.CreateSubscription, false)]
        [TestCase(RequestType.CreateMonitoredItems, false)]
        [TestCase(RequestType.Publish, false)]
        [TestCase(RequestType.ActivateSession, false)]
        [TestCase(RequestType.FindServers, false)]
        public void IsSessionlessServiceFollowsTheServiceSetsOfPartFour(RequestType requestType, bool expected)
        {
            Assert.That(SessionManager.IsSessionlessService(requestType), Is.EqualTo(expected));
        }

        [Test]
        public void ValidateSessionlessRequestRejectsMissingArguments()
        {
            using var manager = new ProbeSessionManager(m_serverMock.Object, m_config);

            Assert.That(
                async () => await manager.ProbeAsync(null!, new SessionlessInvocationOptions()).ConfigureAwait(false),
                Throws.ArgumentNullException);
            Assert.That(
                async () => await manager.ProbeAsync(CreateHttpsChannel(), null!).ConfigureAwait(false),
                Throws.ArgumentNullException);
        }

        [Test]
        public void AddSessionlessInvocationRegistersTheConfiguredOptions()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOpcUa()
                .AddServer(o =>
                {
                    o.ApplicationName = "SessionlessServer";
                    o.ApplicationUri = "urn:localhost:SessionlessServer";
                    o.ProductUri = "urn:localhost:SessionlessServer:Product";
                })
                .AddSessionlessInvocation(o => o.AllowAnonymous = true);

            using ServiceProvider provider = services.BuildServiceProvider();
            SessionlessInvocationOptions? options = provider.GetService<SessionlessInvocationOptions>();

            Assert.That(options, Is.Not.Null);
            Assert.That(options!.AcceptAccessTokens, Is.True);
            Assert.That(options.AllowAnonymous, Is.True);
        }

        [Test]
        public void AddSessionlessInvocationRejectsANullBuilder()
        {
            Assert.That(
                () => OpcUaServerBuilderExtensions.AddSessionlessInvocation(null!),
                Throws.ArgumentNullException);
        }

        [Test]
        public void TheHostedServerAppliesTheOptionsToItsSessionManager()
        {
            var options = new SessionlessInvocationOptions();
            var services = new ServiceCollection();
            services.AddSingleton(options);
            using ServiceProvider provider = services.BuildServiceProvider();
            using var server = new SessionManagerProbeServer(provider, m_telemetry);

            ISessionManager manager = server.CreateManager(m_serverMock.Object, m_config);
            try
            {
                Assert.That(manager, Is.InstanceOf<SessionManager>());
                Assert.That(((SessionManager)manager).SessionlessInvocation, Is.SameAs(options));
            }
            finally
            {
                manager.Dispose();
            }
        }

        [Test]
        public void TheHostedServerAppliesTheOptionsToAFactoryCreatedSessionManager()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOpcUa()
                .AddServer(o =>
                {
                    o.ApplicationName = "SessionlessServer";
                    o.ApplicationUri = "urn:localhost:SessionlessServer";
                    o.ProductUri = "urn:localhost:SessionlessServer:Product";
                })
                .AddSessionManager((_, server, configuration) => new SessionManager(server, configuration))
                .AddSessionlessInvocation();
            using ServiceProvider provider = services.BuildServiceProvider();
            using var server = new SessionManagerProbeServer(provider, m_telemetry);

            using var manager = (SessionManager)server.CreateManager(m_serverMock.Object, m_config);

            Assert.That(manager.SessionlessInvocation, Is.SameAs(provider.GetService<SessionlessInvocationOptions>()));
        }

        [Test]
        public void TheHostedServerKeepsOptionsTheSessionManagerAlreadyHas()
        {
            var configured = new SessionlessInvocationOptions { AllowAnonymous = true };
            using var manager = new SessionManager(m_serverMock.Object, m_config)
            {
                SessionlessInvocation = configured
            };
            var services = new ServiceCollection();
            services.AddSingleton(new SessionlessInvocationOptions());
            services.AddSingleton<ISessionManager>(manager);
            using ServiceProvider provider = services.BuildServiceProvider();
            using var server = new SessionManagerProbeServer(provider, m_telemetry);

            Assert.That(server.CreateManager(m_serverMock.Object, m_config), Is.SameAs(manager));
            Assert.That(manager.SessionlessInvocation, Is.SameAs(configured));
        }

        private static ValueTask<OperationContext> ValidateAsync(
            SessionManager manager,
            SecureChannelContext channel,
            NodeId authenticationToken,
            RequestType requestType = RequestType.Read)
        {
            return manager.ValidateRequestAsync(
                new RequestHeader { AuthenticationToken = authenticationToken },
                channel,
                requestType,
                RequestLifetime.None);
        }

        private static RoleManager CreateEngineerRoleManager()
        {
            var roleManager = new RoleManager();
            ServiceResult result = roleManager.AddIdentity(
                ObjectIds.WellKnownRole_Engineer,
                new IdentityMappingRuleType
                {
                    CriteriaType = IdentityCriteriaType.Role,
                    Criteria = "Engineer"
                });
            Assert.That(ServiceResult.IsGood(result), Is.True);
            return roleManager;
        }

        private static SecureChannelContext CreateHttpsChannel(
            bool secureEndpoint = false,
            byte[]? clientCertificate = null,
            UserTokenType[]? userTokenTypes = null)
        {
            var endpoint = new EndpointDescription
            {
                EndpointUrl = "https://localhost:4843/",
                SecurityMode = secureEndpoint ? MessageSecurityMode.SignAndEncrypt : MessageSecurityMode.None,
                SecurityPolicyUri = secureEndpoint ? SecurityPolicies.Basic256Sha256 : SecurityPolicies.None,
                UserIdentityTokens = new ArrayOf<UserTokenPolicy>(
                    (userTokenTypes ?? [UserTokenType.Anonymous])
                        .Select(t => new UserTokenPolicy(t)).ToArray().AsMemory())
            };
            return new SecureChannelContext(
                "rest",
                endpoint,
                RequestEncoding.Json,
                clientChannelCertificate: clientCertificate);
        }

        private static SecureChannelContext CreateWssChannel(IUserIdentity identity)
        {
            var endpoint = new EndpointDescription
            {
                EndpointUrl = "opc.wss://localhost:4843/",
                TransportProfileUri = Profiles.WssOpenApiTransport,
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None
            };
            return new SecureChannelContext("wss", endpoint, RequestEncoding.Json)
            {
                UpstreamIdentity = identity,
                WssBearerIdentity = identity
            };
        }

        private static SecureChannelContext CreateTcpChannel(
            MessageSecurityMode securityMode,
            byte[]? clientCertificate = null)
        {
            var endpoint = new EndpointDescription
            {
                EndpointUrl = "opc.tcp://localhost:4840",
                SecurityMode = securityMode,
                SecurityPolicyUri = securityMode == MessageSecurityMode.None
                    ? SecurityPolicies.None
                    : SecurityPolicies.Basic256Sha256,
                UserIdentityTokens = [new UserTokenPolicy(UserTokenType.Anonymous)]
            };
            return new SecureChannelContext(
                "tcp",
                endpoint,
                RequestEncoding.Binary,
                clientChannelCertificate: clientCertificate);
        }

        private static IUserIdentity CreateUserNameIdentity(string userName)
        {
            var identity = new Mock<IUserIdentity>();
            identity.Setup(i => i.TokenType).Returns(UserTokenType.UserName);
            identity.Setup(i => i.DisplayName).Returns(userName);
            identity.Setup(i => i.GrantedRoleIds).Returns([]);
            return identity.Object;
        }

        private void UseJwtAuthenticator(IUserIdentity issued)
        {
            var authenticator = new Mock<IUserTokenAuthenticator>();
            authenticator.Setup(a => a.TokenType).Returns(UserTokenType.IssuedToken);
            authenticator.Setup(a => a.IssuedTokenProfileUri).Returns(Profiles.JwtUserToken);
            authenticator
                .Setup(a => a.AuthenticateAsync(It.IsAny<AuthenticationContext>(), It.IsAny<CancellationToken>()))
                .Returns<AuthenticationContext, CancellationToken>((ctx, _) =>
                    new ValueTask<AuthenticationResult>(
                        ctx.TokenHandler is IssuedIdentityTokenHandler jwt &&
                        Encoding.UTF8.GetString(jwt.DecryptedTokenData!) == kGoodAccessToken
                            ? AuthenticationResult.Accept(issued)
                            : AuthenticationResult.Reject(new ServiceResult(StatusCodes.BadIdentityTokenRejected))));
            m_serverMock.Setup(s => s.IdentityRegistry).Returns(new ServerIdentityRegistry(authenticator.Object));
        }

        private sealed class ProbeSessionManager : SessionManager
        {
            public ProbeSessionManager(IServerInternal server, ApplicationConfiguration configuration)
                : base(server, configuration)
            {
            }

            public ValueTask<IUserIdentity> ProbeAsync(
                SecureChannelContext channel,
                SessionlessInvocationOptions options)
            {
                return ValidateSessionlessRequestAsync(NodeId.Null, channel, options, CancellationToken.None);
            }
        }

        private sealed class SessionManagerProbeServer : DependencyInjectionStandardServer
        {
            public SessionManagerProbeServer(IServiceProvider services, ITelemetryContext telemetry)
                : base(services, telemetry, TimeProvider.System)
            {
            }

            public ISessionManager CreateManager(IServerInternal server, ApplicationConfiguration configuration)
            {
                return CreateSessionManager(server, configuration);
            }
        }
    }
}
