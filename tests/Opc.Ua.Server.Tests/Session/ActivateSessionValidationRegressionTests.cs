// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;
using ServerSession = Opc.Ua.Server.Session;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Regression tests for the identity token and signature checks that
    /// ActivateSession runs in <see cref="ServerSession.ValidateBeforeActivateAsync"/>
    /// and for the security diagnostics it records (OPC 10000-4 5.7.3, OPC 10000-5 12.12).
    /// </summary>
    [TestFixture]
    [Category("Session")]
    [Parallelizable]
    public sealed class ActivateSessionValidationRegressionTests
    {
        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_serverMock = new Mock<IServerInternal>().WithServerDefaults();
            m_serverMock.Setup(s => s.Telemetry).Returns(m_telemetry);
            m_serverMock.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
            m_serverMock.Setup(s => s.SessionManager).Returns(new Mock<ISessionManager>().Object);
            m_serverCertificate = CertificateBuilder.Create("CN=ActivateSessionValidationServer").CreateForRSA();
        }

        [TearDown]
        public void TearDown()
        {
            m_serverCertificate?.Dispose();
        }

        /// <summary>
        /// AS-4: an AnonymousIdentityToken that names a policy must conform to an
        /// anonymous UserTokenPolicy of the endpoint (Part 4 7.40.3); an unknown or
        /// non-anonymous PolicyId is Bad_IdentityTokenInvalid. Only a token without
        /// PolicyId falls back to the first anonymous policy.
        /// </summary>
        [TestCase("does-not-exist", null)]
        [TestCase("user", null)]
        [TestCase("anon-2", "anon-2")]
        [TestCase("", "anon-1")]
        [TestCase(null, "anon-1")]
        public async Task AnonymousTokenPolicyIdMustNameAnAnonymousPolicyAsync(
            string? policyId,
            string? expectedPolicyId)
        {
            EndpointDescription endpoint = CreateEndpoint(
                tokens:
                [
                    new UserTokenPolicy { PolicyId = "anon-1", TokenType = UserTokenType.Anonymous },
                    new UserTokenPolicy
                    {
                        PolicyId = "user",
                        TokenType = UserTokenType.UserName,
                        SecurityPolicyUri = SecurityPolicies.None
                    },
                    new UserTokenPolicy { PolicyId = "anon-2", TokenType = UserTokenType.Anonymous }
                ]);
            using ServerSession session = CreateSession(endpoint);
            using OperationContext context = CreateContext(endpoint);
            var token = new ExtensionObject(new AnonymousIdentityToken { PolicyId = policyId! });

            if (expectedPolicyId == null)
            {
                ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await session.ValidateBeforeActivateAsync(
                        context, new SignatureData(), token, new SignatureData(),
                        CancellationToken.None).ConfigureAwait(false));
                Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenInvalid));
                return;
            }

            (IUserIdentityTokenHandler handler, UserTokenPolicy? policy) =
                await session.ValidateBeforeActivateAsync(
                    context, new SignatureData(), token, new SignatureData(),
                    CancellationToken.None).ConfigureAwait(false);
            Assert.That(handler.TokenType, Is.EqualTo(UserTokenType.Anonymous));
            Assert.That(policy!.PolicyId, Is.EqualTo(expectedPolicyId));
        }

        /// <summary>
        /// AS-5: a client signature with an unexpected algorithm is a missing or
        /// invalid client signature, Bad_ApplicationSignatureInvalid (Part 4 5.7.3.3),
        /// not the channel-level Bad_SecurityChecksFailed of the shared check.
        /// </summary>
        [Test]
        public async Task ClientSignatureWithUnexpectedAlgorithmIsApplicationSignatureInvalid()
        {
            using Certificate clientCertificate =
                CertificateBuilder.Create("CN=ActivateSessionValidationClient").CreateForRSA();
            EndpointDescription endpoint = CreateEndpoint(
                SecurityPolicies.Basic256Sha256, MessageSecurityMode.Sign);
            using ServerSession session = CreateSession(endpoint, clientCertificate);
            using OperationContext context = CreateContext(endpoint);
            var clientSignature = new SignatureData
            {
                Algorithm = SecurityAlgorithms.RsaSha1,
                Signature = new byte[] { 1, 2, 3, 4 }.ToByteString()
            };

            ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await session.ValidateBeforeActivateAsync(
                    context, clientSignature, default, new SignatureData(),
                    CancellationToken.None).ConfigureAwait(false));
            Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadApplicationSignatureInvalid));
        }

        /// <summary>
        /// AS-5: an identity token that is not a UserIdentityToken is
        /// Bad_IdentityTokenInvalid (Part 4 5.7.3.3), as on the regular path, rather
        /// than Bad_UserAccessDenied.
        /// </summary>
        [Test]
        public async Task UndecodableIdentityTokenIsIdentityTokenInvalid()
        {
            EndpointDescription endpoint = CreateEndpoint(
                tokens: [new UserTokenPolicy { PolicyId = "anon", TokenType = UserTokenType.Anonymous }]);
            using ServerSession session = CreateSession(endpoint);
            using OperationContext context = CreateContext(endpoint);
            var token = new ExtensionObject(new ExpandedNodeId(9999u, 1), "{}");

            ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await session.ValidateBeforeActivateAsync(
                    context, new SignatureData(), token, new SignatureData(),
                    CancellationToken.None).ConfigureAwait(false));
            Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenInvalid));
        }

        /// <summary>
        /// AS-6: ClientUserIdOfSession names the user authenticated when the session
        /// was created (Part 5 12.12); a later identity change only extends
        /// ClientUserIdHistory.
        /// </summary>
        [Test]
        public async Task ClientUserIdOfSessionKeepsTheFirstActivatedUserAsync()
        {
            EndpointDescription endpoint = CreateEndpoint(
                tokens:
                [
                    new UserTokenPolicy
                    {
                        PolicyId = "user",
                        TokenType = UserTokenType.UserName,
                        SecurityPolicyUri = SecurityPolicies.None
                    }
                ]);
            using ServerSession session = CreateSession(endpoint);
            using OperationContext context = CreateContext(endpoint);

            await ActivateAsUserAsync(session, context, "alice").ConfigureAwait(false);
            await ActivateAsUserAsync(session, context, "bob").ConfigureAwait(false);

            SessionSecurityDiagnosticsDataType diagnostics = GetSecurityDiagnostics(session);
            Assert.That(diagnostics.ClientUserIdOfSession, Is.EqualTo("alice"));
            Assert.That((string[])[.. diagnostics.ClientUserIdHistory], Is.EqualTo(s_aliceThenBob));
        }

        /// <summary>
        /// Every translated text scans the preferred locales of the session, so only a
        /// bounded number of the LocaleIds of ActivateSession take part in translation.
        /// The diagnostics still report the LocaleIds as the client sent them.
        /// </summary>
        [Test]
        public async Task PreferredLocalesOfSessionAreBoundedAsync()
        {
            EndpointDescription endpoint = CreateEndpoint(
                tokens:
                [
                    new UserTokenPolicy
                    {
                        PolicyId = "user",
                        TokenType = UserTokenType.UserName,
                        SecurityPolicyUri = SecurityPolicies.None
                    }
                ]);
            using ServerSession session = CreateSession(endpoint);
            using OperationContext context = CreateContext(endpoint);
            var token = new UserNameIdentityToken
            {
                PolicyId = "user",
                UserName = "alice",
                Password = new ByteString(new byte[] { 1, 2, 3 })
            };
            (IUserIdentityTokenHandler handler, UserTokenPolicy? _) =
                await session.ValidateBeforeActivateAsync(
                    context, new SignatureData(), new ExtensionObject(token), new SignatureData(),
                    CancellationToken.None).ConfigureAwait(false);
            var identity = new UserIdentity(handler);

            const int kRequested = 5000;
            string[] localeIds = new string[kRequested];
            for (int ii = 0; ii < kRequested; ii++)
            {
                localeIds[ii] = FormattableString.Invariant($"zz-{ii:D4}");
            }
            localeIds[1] = null!;

            session.Activate(
                context,
                handler,
                identity,
                identity,
                new ArrayOf<string>(localeIds),
                Nonce.CreateNonce(SecurityPolicies.None));

            string[] preferred = [.. session.PreferredLocales];
            Assert.That(preferred, Has.Length.EqualTo(64));
            Assert.That(preferred[0], Is.EqualTo("zz-0000"));
            Assert.That(preferred[1], Is.EqualTo("zz-0002"));
            Assert.That(preferred[63], Is.EqualTo("zz-0064"));
            Assert.That(session.SessionDiagnostics.LocaleIds.Count, Is.EqualTo(kRequested));
        }
        private static async Task ActivateAsUserAsync(
            ServerSession session,
            OperationContext context,
            string userName)
        {
            var token = new UserNameIdentityToken
            {
                PolicyId = "user",
                UserName = userName,
                Password = new ByteString(new byte[] { 1, 2, 3 })
            };
            (IUserIdentityTokenHandler handler, UserTokenPolicy? _) =
                await session.ValidateBeforeActivateAsync(
                    context, new SignatureData(), new ExtensionObject(token), new SignatureData(),
                    CancellationToken.None).ConfigureAwait(false);
            var identity = new UserIdentity(handler);
            session.Activate(
                context,
                handler,
                identity,
                identity,
                default,
                Nonce.CreateNonce(SecurityPolicies.None));
        }

        private static SessionSecurityDiagnosticsDataType GetSecurityDiagnostics(ServerSession session)
        {
            return (SessionSecurityDiagnosticsDataType)typeof(ServerSession)
                .GetField("m_securityDiagnostics", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(session)!;
        }

        private static EndpointDescription CreateEndpoint(
            string securityPolicyUri = SecurityPolicies.None,
            MessageSecurityMode securityMode = MessageSecurityMode.None,
            UserTokenPolicy[]? tokens = null)
        {
            return new EndpointDescription
            {
                EndpointUrl = "opc.tcp://localhost:4840/ActivateSessionValidation",
                SecurityMode = securityMode,
                SecurityPolicyUri = securityPolicyUri,
                UserIdentityTokens = tokens != null ? new ArrayOf<UserTokenPolicy>(tokens) : default
            };
        }

        private static OperationContext CreateContext(EndpointDescription endpoint)
        {
            var channelContext = new SecureChannelContext("channel-1", endpoint, RequestEncoding.Binary);
            return new OperationContext(
                new RequestHeader(), channelContext, RequestType.ActivateSession, RequestLifetime.None);
        }

        private ServerSession CreateSession(
            EndpointDescription endpoint,
            Certificate? clientCertificate = null)
        {
            using OperationContext context = CreateContext(endpoint);
            return new ServerSession(
                context,
                m_serverMock.Object,
                m_serverCertificate,
                new NodeId(Guid.NewGuid()),
                ByteString.Empty,
                Nonce.CreateNonce(SecurityPolicies.None),
                "ActivateSessionValidation",
                new ApplicationDescription { ApplicationUri = "urn:activate-session-validation:client" },
                endpoint.EndpointUrl!,
                clientCertificate?.AddRef()!,
                [],
                60_000,
                10,
                10);
        }

        private static readonly string[] s_aliceThenBob = ["alice", "bob"];
        private ITelemetryContext m_telemetry = null!;
        private Mock<IServerInternal> m_serverMock = null!;
        private Certificate m_serverCertificate = null!;
    }
}
