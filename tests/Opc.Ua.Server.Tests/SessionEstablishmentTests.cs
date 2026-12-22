// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests <see cref="SessionEstablishment"/> on its own: a fake host stands in for the
    /// server's overridable steps and fakes stand in for its services, so no server is
    /// started.
    /// </summary>
    [TestFixture]
    [Category("Session")]
    [Parallelizable]
    public class SessionEstablishmentTests
    {
        private static readonly ITelemetryContext s_telemetry = NUnitTelemetryContext.Create();

        [Test]
        public async Task CreateSessionReturnsTheCreatedSessionAndAuditsItAsync()
        {
            using var fixture = new Fixture();
            ByteString serverNonce = ByteString.From(new byte[32]);
            fixture.SetupCreateSession(serverNonce);

            CreateSessionResponse response = await fixture.CreateSessionAsync().ConfigureAwait(false);

            Assert.That(response.SessionId, Is.EqualTo(Fixture.SessionId));
            Assert.That(response.AuthenticationToken, Is.EqualTo(Fixture.AuthenticationToken));
            Assert.That(response.ServerNonce, Is.EqualTo(serverNonce));
            Assert.That(response.RevisedSessionTimeout, Is.EqualTo(60000));
            Assert.That(response.MaxRequestMessageSize, Is.EqualTo((uint)Fixture.MaxMessageSize));
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(fixture.Diagnostics.CurrentSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.CumulatedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.Zero);
            Assert.That(fixture.Host.EndpointRequests, Is.EqualTo(1));
            Assert.That(fixture.Host.CompletedRequests, Is.EqualTo(1));
            Assert.That(fixture.Admission.ReleasedLeases, Is.EqualTo(1));
            AuditCreateSessionEventState audit = fixture.SingleAudit<AuditCreateSessionEventState>();
            Assert.That(audit.Status!.Value, Is.True);
        }

        [Test]
        public async Task CreateSessionRejectsAnOverlongClientNonceOnANoneChannelAsync()
        {
            using var fixture = new Fixture();
            fixture.SetupCreateSession(ByteString.From(new byte[32]));

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.CreateSessionAsync(clientNonce: ByteString.From(new byte[129])).AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadNonceInvalid));
            Assert.That(fixture.Host.TranslatedFaults.Single().StatusCode, Is.EqualTo(StatusCodes.BadNonceInvalid));
            fixture.SessionManager.Verify(NoCreateSession(), Times.Never);
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.RejectedRequestsCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.SecurityRejectedSessionCount, Is.Zero);
            Assert.That(fixture.Host.CompletedRequests, Is.EqualTo(1));
            Assert.That(fixture.Admission.ReleasedLeases, Is.EqualTo(1));
            AuditCreateSessionEventState audit = fixture.SingleAudit<AuditCreateSessionEventState>();
            Assert.That(audit.Status!.Value, Is.False);
        }

        [Test]
        [Property("Compliance", "Security Certificate Validation | 004")]
        [Property("Compliance", "Security Certificate Validation | 012")]
        public async Task CreateSessionRejectsAMissingClientCertificateOnASecureChannelAsync()
        {
            // the default hook masks the certificate error for the client (Part 4 6.1.3).
            using var fixture = new Fixture(MessageSecurityMode.Sign);

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.CreateSessionAsync(clientNonce: ByteString.From(new byte[32])).AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            Assert.That(fixture.Host.CertificateErrors.Single(), Is.EqualTo(StatusCodes.BadCertificateInvalid));
            Assert.That(fixture.Host.AuditedCertificateErrors, Is.EqualTo(1));
            fixture.SessionManager.Verify(NoCreateSession(), Times.Never);
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.SecurityRejectedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.SecurityRejectedRequestsCount, Is.EqualTo(1));
        }

        [Test]
        public async Task CreateSessionHonoursAHostThatAcceptsTheCertificateErrorAsync()
        {
            using var fixture = new Fixture(MessageSecurityMode.Sign);
            fixture.Host.AcceptCertificateErrors = true;

            // the accepted certificate error lets the request reach the nonce check,
            // which then rejects the short nonce.
            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.CreateSessionAsync(clientNonce: ByteString.From(new byte[8])).AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadNonceInvalid));
            Assert.That(fixture.Host.CertificateErrors.Single(), Is.EqualTo(StatusCodes.BadCertificateInvalid));
            Assert.That(fixture.Diagnostics.SecurityRejectedSessionCount, Is.Zero);
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.EqualTo(1));
        }

        [Test]
        public async Task CreateSessionAuditsAnEndpointUrlMismatchAndKeepsTheSessionAsync()
        {
            using var fixture = new Fixture();
            fixture.SetupCreateSession(ByteString.From(new byte[32]));

            CreateSessionResponse response = await fixture.CreateSessionAsync(endpointUrl: "not an absolute url")
                .ConfigureAwait(false);

            Assert.That(response.SessionId, Is.EqualTo(Fixture.SessionId));
            Assert.That(fixture.Audits.OfType<AuditUrlMismatchEventState>().Count(), Is.EqualTo(1));
            Assert.That(fixture.SingleAudit<AuditCreateSessionEventState>().Status!.Value, Is.True);
            Assert.That(fixture.Host.EndpointUrls.Single(), Is.EqualTo("not an absolute url"));
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.Zero);
        }

        [Test]
        public async Task CreateSessionRefusedByAdmissionIsAuditedAndCountedAsync()
        {
            using var fixture = new Fixture();
            fixture.Admission.Refusal = StatusCodes.BadServerTooBusy;

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.CreateSessionAsync().AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadServerTooBusy));
            Assert.That(fixture.Host.ValidatedRequests, Is.Zero);
            Assert.That(fixture.Host.CompletedRequests, Is.Zero);
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.RejectedRequestsCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.SecurityRejectedSessionCount, Is.Zero);
            AuditCreateSessionEventState audit = fixture.SingleAudit<AuditCreateSessionEventState>();
            Assert.That(audit.Status!.Value, Is.False);
        }

        [Test]
        public async Task CreateSessionRefusedWhileTheServerIsStoppedKeepsTheRejectionAsync()
        {
            using var fixture = new Fixture();
            fixture.Admission.Refusal = StatusCodes.BadServerHalted;
            fixture.Started = false;

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.CreateSessionAsync().AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadServerHalted));
            Assert.That(fixture.Audits, Is.Empty);
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.Zero);
        }

        [Test]
        public async Task CreateSessionWhileNothingIsBoundFailsHaltedBeforeAdmissionAsync()
        {
            using var fixture = new Fixture();
            fixture.Started = false;

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.CreateSessionAsync().AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadServerHalted));
            Assert.That(fixture.Admission.Attempts, Is.Zero);
            Assert.That(fixture.Host.CompletedRequests, Is.Zero);
        }

        [Test]
        public async Task ActivateSessionWhileNothingIsBoundFailsHaltedAndCompletesTheRequestAsync()
        {
            using var fixture = new Fixture();
            fixture.Started = false;

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.ActivateSessionAsync().AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadServerHalted));
            Assert.That(fixture.Host.CompletedRequests, Is.EqualTo(1));
            Assert.That(fixture.Admission.ReleasedLeases, Is.EqualTo(1));
        }

        [Test]
        public void ServiceStateMachinesKeepNoRuntimeAcrossAwaits()
        {
            // a field of a service's async state machine is allocated with the state
            // machine on every request that suspends; the services read the bound
            // runtime at each use instead.
            var stateMachines = new List<Type>();
            var pending = new Stack<Type>([typeof(SessionEstablishment)]);
            while (pending.Count > 0)
            {
                foreach (Type nested in pending.Pop().GetNestedTypes(BindingFlags.NonPublic))
                {
                    pending.Push(nested);
                    if (typeof(IAsyncStateMachine).IsAssignableFrom(nested))
                    {
                        stateMachines.Add(nested);
                    }
                }
            }

            Assert.That(stateMachines, Is.Not.Empty);
            string[] runtimeFields = [.. stateMachines
                .SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                .Where(f => f.FieldType == typeof(SessionEstablishmentRuntime) ||
                    f.FieldType == typeof(IServerInternal))
                .Select(f => f.DeclaringType!.Name + "." + f.Name)];
            Assert.That(runtimeFields, Is.Empty);
        }

        [Test]
        public async Task CreateSessionOverTheSessionLimitIsRejectedAuditedAndCountedAsync()
        {
            using var fixture = new Fixture();
            fixture.SessionManager
                .Setup(NoCreateSession())
                .ThrowsAsync(new ServiceResultException(StatusCodes.BadTooManySessions));

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.CreateSessionAsync().AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadTooManySessions));
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.CurrentSessionCount, Is.Zero);
            Assert.That(fixture.Diagnostics.CumulatedSessionCount, Is.Zero);
            Assert.That(fixture.Host.CompletedRequests, Is.EqualTo(1));
            Assert.That(fixture.Admission.ReleasedLeases, Is.EqualTo(1));
            Assert.That(fixture.SingleAudit<AuditCreateSessionEventState>().Status!.Value, Is.False);
            fixture.SessionManager.Verify(
                m => m.CloseSessionAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task CreateSessionClosesTheSessionWhenAStepAfterCreationFailsAsync()
        {
            using var fixture = new Fixture();
            fixture.SetupCreateSession(ByteString.From(new byte[32]));
            fixture.Host.CreateSessionParametersFault = StatusCodes.BadInvalidArgument;

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.CreateSessionAsync().AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            fixture.SessionManager.Verify(
                m => m.CloseSessionAsync(Fixture.SessionId, It.IsAny<CancellationToken>()),
                Times.Once);
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.CumulatedSessionCount, Is.Zero);
        }

        [Test]
        public async Task ActivateSessionReturnsTheNonceNotifiesAndAuditsAsync()
        {
            using var fixture = new Fixture();
            ByteString nonce = ByteString.From(new byte[32]);
            fixture.SetupActivateSession(identityChanged: true, nonce, ServiceResult.Good);

            ActivateSessionResponse response = await fixture.ActivateSessionAsync().ConfigureAwait(false);

            Assert.That(response.ServerNonce, Is.EqualTo(nonce));
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.ResponseHeader.AdditionalHeader.IsNull, Is.True);
            fixture.NodeManager.Verify(
                m => m.SessionActivatedAsync(It.IsAny<OperationContext>(), Fixture.SessionId, It.IsAny<CancellationToken>()),
                Times.Once);
            Assert.That(fixture.SingleAudit<AuditActivateSessionEventState>().Status!.Value, Is.True);
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.Zero);
            Assert.That(fixture.Host.CompletedRequests, Is.EqualTo(1));
            Assert.That(fixture.Admission.ReleasedLeases, Is.EqualTo(1));
        }

        [Test]
        [Property("Compliance", "Security Certificate Validation | 054")]
        public async Task ActivateSessionWithABadClientSignatureIsASecurityRejectionAsync()
        {
            using var fixture = new Fixture();
            fixture.SetupActivateSessionFault(StatusCodes.BadApplicationSignatureInvalid);

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.ActivateSessionAsync().AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadApplicationSignatureInvalid));
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.SecurityRejectedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.SecurityRejectedRequestsCount, Is.EqualTo(1));
            Assert.That(fixture.SingleAudit<AuditActivateSessionEventState>().Status!.Value, Is.False);
            Assert.That(fixture.Host.TranslatedLocales.Single(), Is.EqualTo(Fixture.LocaleIds));
            Assert.That(fixture.Host.CompletedRequests, Is.EqualTo(1));
        }

        [Test]
        public async Task ActivateSessionWithABadUserTokenIsAuditedWithTheTokenAsync()
        {
            using var fixture = new Fixture();
            fixture.SetupActivateSessionFault(StatusCodes.BadIdentityTokenInvalid);
            var token = new UserNameIdentityToken { PolicyId = "username", UserName = "user" };

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.ActivateSessionAsync(new ExtensionObject(token)).AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenInvalid));
            Assert.That(fixture.Diagnostics.SecurityRejectedSessionCount, Is.EqualTo(1));
            AuditActivateSessionEventState audit = fixture.SingleAudit<AuditActivateSessionEventState>();
            Assert.That(audit.Status!.Value, Is.False);
            fixture.NodeManager.Verify(
                m => m.SessionActivatedAsync(It.IsAny<OperationContext>(), It.IsAny<NodeId>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task ActivateSessionLeavesIdentityResolutionToTheSessionManagerAsync()
        {
            // The identity registry is asked first inside SessionManager (SS-3). The
            // component hands the token over untouched and does not resolve the
            // identity itself, and the registry's success code reaches the client.
            using var fixture = new Fixture();
            var token = new ExtensionObject(new UserNameIdentityToken { PolicyId = "username", UserName = "user" });
            fixture.SetupActivateSession(
                identityChanged: false,
                ByteString.From(new byte[32]),
                new ServiceResult(StatusCodes.GoodPasswordChangeRequired));

            ActivateSessionResponse response = await fixture.ActivateSessionAsync(token).ConfigureAwait(false);

            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.GoodPasswordChangeRequired));
            fixture.SessionManager.Verify(
                m => m.ActivateSessionAsync(
                    It.IsAny<OperationContext>(),
                    Fixture.AuthenticationToken,
                    It.IsAny<SignatureData?>(),
                    token,
                    It.IsAny<SignatureData?>(),
                    It.IsAny<ArrayOf<string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            fixture.NodeManager.Verify(
                m => m.SessionActivatedAsync(It.IsAny<OperationContext>(), It.IsAny<NodeId>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task ActivateSessionReturnsTheParametersOfAnOverriddenHookAsync()
        {
            using var fixture = new Fixture();
            fixture.SetupActivateSession(identityChanged: false, ByteString.From(new byte[32]), ServiceResult.Good);
            fixture.Host.ActivateSessionParameters = new AdditionalParametersType
            {
                Parameters =
                [
                    new KeyValuePair { Key = QualifiedName.From("Custom"), Value = new Variant("value") }
                ]
            };

            ActivateSessionResponse response = await fixture.ActivateSessionAsync().ConfigureAwait(false);

            Assert.That(
                response.ResponseHeader.AdditionalHeader.TryGetValue(out AdditionalParametersType? parameters),
                Is.True);
            Assert.That(parameters!.Parameters.ToArray()!.Single().Key, Is.EqualTo(QualifiedName.From("Custom")));
            Assert.That(fixture.Host.ActivateSessionParameterCalls, Is.EqualTo(1));
        }

        [Test]
        public async Task ActivateSessionOfASessionClosedDuringActivationFailsAsync()
        {
            using var fixture = new Fixture();
            fixture.SetupActivateSession(identityChanged: false, ByteString.From(new byte[32]), ServiceResult.Good);
            Assert.That(fixture.Session.MarkClosing(), Is.True);

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.ActivateSessionAsync().AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadSessionClosed));
            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.SecurityRejectedSessionCount, Is.Zero);
        }

        [Test]
        public async Task ActivateSessionAuditsAndCountsAnUnexpectedExceptionAsync()
        {
            using var fixture = new Fixture();
            fixture.SessionManager
                .Setup(m => m.ActivateSessionAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<SignatureData?>(),
                    It.IsAny<ExtensionObject>(),
                    It.IsAny<SignatureData?>(),
                    It.IsAny<ArrayOf<string>>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("boom"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.ActivateSessionAsync().AsTask());

            Assert.That(fixture.Diagnostics.RejectedSessionCount, Is.EqualTo(1));
            Assert.That(fixture.Diagnostics.SecurityRejectedSessionCount, Is.Zero);
            Assert.That(fixture.Host.TranslatedFaults, Is.Empty);
            Assert.That(fixture.SingleAudit<AuditActivateSessionEventState>().Status!.Value, Is.False);
        }

        [Test]
        public async Task ActivateSessionRefusedByAdmissionIsNotValidatedAsync()
        {
            using var fixture = new Fixture();
            fixture.Admission.Refusal = StatusCodes.BadServerTooBusy;

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => fixture.ActivateSessionAsync().AsTask());

            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadServerTooBusy));
            Assert.That(fixture.Host.ValidatedRequests, Is.Zero);
            Assert.That(fixture.Audits, Is.Empty);
        }

        [Test]
        public void IsSecurityErrorClassifiesSecurityStatusCodes()
        {
            Assert.That(SessionEstablishment.IsSecurityError(StatusCodes.BadApplicationSignatureInvalid), Is.True);
            Assert.That(SessionEstablishment.IsSecurityError(StatusCodes.BadIdentityTokenInvalid), Is.True);
            Assert.That(SessionEstablishment.IsSecurityError(StatusCodes.BadNonceInvalid), Is.False);
            Assert.That(SessionEstablishment.IsSecurityError(StatusCodes.BadTooManySessions), Is.False);
        }

        private static System.Linq.Expressions.Expression<Func<SessionManager, ValueTask<CreateSessionResult>>> NoCreateSession()
        {
            return m => m.CreateSessionAsync(
                It.IsAny<OperationContext>(),
                It.IsAny<Certificate>(),
                It.IsAny<string?>(),
                It.IsAny<ByteString>(),
                It.IsAny<ApplicationDescription?>(),
                It.IsAny<string?>(),
                It.IsAny<Certificate?>(),
                It.IsAny<CertificateCollection?>(),
                It.IsAny<double>(),
                It.IsAny<uint>(),
                It.IsAny<CancellationToken>());
        }

        /// <summary>
        /// The component under test with its fake host and fake services.
        /// </summary>
        private sealed class Fixture : IDisposable
        {
            public const int MaxMessageSize = 4 * 1024 * 1024;
            public const int MinNonceLength = 32;
            public static readonly NodeId SessionId = new(Guid.NewGuid(), 1);
            public static readonly NodeId AuthenticationToken = new(Guid.NewGuid(), 0);
            public static readonly ArrayOf<string> LocaleIds = ["en-US"];

            public Fixture(MessageSecurityMode securityMode = MessageSecurityMode.None)
            {
                m_endpoint = new EndpointDescription
                {
                    EndpointUrl = "opc.tcp://localhost:4840",
                    SecurityMode = securityMode,
                    SecurityPolicyUri = securityMode == MessageSecurityMode.None
                        ? SecurityPolicies.None
                        : SecurityPolicies.Basic256Sha256,
                    TransportProfileUri = Profiles.UaTcpTransport,
                    UserIdentityTokens = []
                };
                m_channel = new SecureChannelContext("channel-1", m_endpoint, RequestEncoding.Binary);
                m_certificateManager = new CertificateManager(s_telemetry);
                m_auditContext = new SystemContext(s_telemetry) { NamespaceUris = new NamespaceTable() };

                ServerInternal.SetupGet(s => s.Telemetry).Returns(s_telemetry);
                ServerInternal.SetupGet(s => s.NamespaceUris).Returns(new NamespaceTable());
                Session = TestSessions.Create(ServerInternal.Object, sessionId: SessionId);
                SessionManager = new Mock<SessionManager>(
                    ServerInternal.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() });
                // the session lookup is not virtual; the proxy answers it through the interface.
                SessionManager.As<ISessionManager>()
                    .Setup(m => m.GetSession(AuthenticationToken))
                    .Returns(Session);
                ServerInternal.SetupGet(s => s.SessionManager).Returns(SessionManager.Object);
                ServerInternal.SetupGet(s => s.NodeManager).Returns(NodeManager.Object);
                ServerInternal.SetupGet(s => s.Auditing).Returns(true);
                ServerInternal.SetupGet(s => s.DefaultAuditContext).Returns(m_auditContext);
                ServerInternal
                    .Setup(s => s.ReportAuditEvent(It.IsAny<ISystemContext>(), It.IsAny<AuditEventState>()))
                    .Callback<ISystemContext, AuditEventState>((_, e) => Audits.Add(e));
                ServerInternal
                    .Setup(s => s.UpdateServerDiagnostics(It.IsAny<Action<ServerDiagnosticsSummaryDataType>>()))
                    .Callback<Action<ServerDiagnosticsSummaryDataType>>(update => update(Diagnostics));

                NodeManager
                    .Setup(m => m.SessionActivatedAsync(
                        It.IsAny<OperationContext>(), It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns(default(ValueTask));
                SessionManager
                    .Setup(m => m.CloseSessionAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns(default(ValueTask));

                Component = new SessionEstablishment(
                    Host,
                    Admission,
                    s_telemetry.CreateLogger<SessionEstablishmentTests>());
                Started = true;
            }

            public SessionEstablishment Component { get; }
            public FakeHost Host { get; } = new();
            public FakeAdmission Admission { get; } = new();
            public Mock<IServerInternal> ServerInternal { get; } = new();
            public Mock<SessionManager> SessionManager { get; }
            public Mock<IMasterNodeManager> NodeManager { get; } = new();
            public Session Session { get; }
            public ServerDiagnosticsSummaryDataType Diagnostics { get; } = new();
            public List<AuditEventState> Audits { get; } = [];
            public bool Started
            {
                get => m_started;
                set
                {
                    m_started = value;
                    if (value)
                    {
                        Component.Bind(new SessionEstablishmentRuntime(
                            ServerInternal.Object, m_certificateManager, MaxMessageSize, MinNonceLength));
                    }
                    else
                    {
                        Component.Unbind();
                    }
                }
            }

            public T SingleAudit<T>() where T : AuditEventState
            {
                return Audits.OfType<T>().Single(e => e.GetType() == typeof(T));
            }

            public void SetupCreateSession(ByteString serverNonce)
            {
                SessionManager
                    .Setup(NoCreateSession())
                    .ReturnsAsync(new CreateSessionResult
                    {
                        Session = Session,
                        SessionId = SessionId,
                        AuthenticationToken = AuthenticationToken,
                        ServerNonce = serverNonce,
                        RevisedSessionTimeout = 60000
                    });
            }

            public void SetupActivateSession(bool identityChanged, ByteString nonce, ServiceResult status)
            {
                SessionManager
                    .Setup(m => m.ActivateSessionAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<NodeId>(),
                        It.IsAny<SignatureData?>(),
                        It.IsAny<ExtensionObject>(),
                        It.IsAny<SignatureData?>(),
                        It.IsAny<ArrayOf<string>>(),
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync((identityChanged, nonce, status));
            }

            public void SetupActivateSessionFault(StatusCode statusCode)
            {
                SessionManager
                    .Setup(m => m.ActivateSessionAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<NodeId>(),
                        It.IsAny<SignatureData?>(),
                        It.IsAny<ExtensionObject>(),
                        It.IsAny<SignatureData?>(),
                        It.IsAny<ArrayOf<string>>(),
                        It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new ServiceResultException(statusCode));
            }

            public ValueTask<CreateSessionResponse> CreateSessionAsync(
                ByteString clientNonce = default,
                string? endpointUrl = null)
            {
                return Component.CreateSessionAsync(
                    m_channel,
                    new RequestHeader { RequestHandle = 7, AuditEntryId = "audit-create" },
                    new ApplicationDescription { ApplicationUri = "urn:client" },
                    serverUri: null,
                    endpointUrl,
                    "session",
                    clientNonce,
                    default,
                    60000,
                    0,
                    RequestLifetime.None);
            }

            public ValueTask<ActivateSessionResponse> ActivateSessionAsync(ExtensionObject userIdentityToken = default)
            {
                return Component.ActivateSessionAsync(
                    m_channel,
                    new RequestHeader
                    {
                        RequestHandle = 8,
                        AuditEntryId = "audit-activate",
                        AuthenticationToken = AuthenticationToken
                    },
                    new SignatureData(),
                    default,
                    LocaleIds,
                    userIdentityToken,
                    null,
                    RequestLifetime.None);
            }

            public void Dispose()
            {
                m_certificateManager.Dispose();
                Session.Dispose();
            }

            private readonly EndpointDescription m_endpoint;
            private readonly SecureChannelContext m_channel;
            private readonly CertificateManager m_certificateManager;
            private readonly SystemContext m_auditContext;
            private bool m_started;
        }

        /// <summary>
        /// A host that records what the component calls back for and behaves like the
        /// default <see cref="StandardServer"/> unless a test changes it.
        /// </summary>
        private sealed class FakeHost : ISessionEstablishmentHost
        {
            public int ValidatedRequests { get; private set; }
            public int CompletedRequests { get; private set; }
            public int EndpointRequests { get; private set; }
            public int AuditedCertificateErrors { get; private set; }
            public int ActivateSessionParameterCalls { get; private set; }
            public List<StatusCode> CertificateErrors { get; } = [];
            public List<ServiceResultException> TranslatedFaults { get; } = [];
            public List<ArrayOf<string>> TranslatedLocales { get; } = [];
            public List<string?> EndpointUrls { get; } = [];
            public bool AcceptCertificateErrors { get; set; }
            public StatusCode CreateSessionParametersFault { get; set; } = StatusCodes.Good;
            public AdditionalParametersType? ActivateSessionParameters { get; set; }

            public ValueTask<OperationContext> ValidateRequestAsync(
                SecureChannelContext secureChannelContext,
                [System.Diagnostics.CodeAnalysis.NotNull] RequestHeader? requestHeader,
                RequestType requestType,
                RequestLifetime requestLifetime)
            {
                requestHeader ??= new RequestHeader();
                ValidatedRequests++;
                return new ValueTask<OperationContext>(
                    new OperationContext(requestHeader, secureChannelContext, requestType, requestLifetime));
            }

            public void OnRequestComplete(OperationContext context)
            {
                CompletedRequests++;
            }

            public ResponseHeader CreateResponse(RequestHeader requestHeader, StatusCode statusCode)
            {
                return new ResponseHeader { RequestHandle = requestHeader.RequestHandle, ServiceResult = statusCode };
            }

            public ServiceResultException TranslateException(
                DiagnosticsMasks diagnosticsMasks,
                ArrayOf<string> preferredLocales,
                ServiceResultException e)
            {
                TranslatedFaults.Add(e);
                TranslatedLocales.Add(preferredLocales);
                return e;
            }

            public void ReportAuditCertificateEvent(Certificate clientCertificate, Exception exception)
            {
                AuditedCertificateErrors++;
            }

            public void OnApplicationCertificateError(ByteString clientCertificate, ServiceResult result)
            {
                CertificateErrors.Add(result.StatusCode);
                if (!AcceptCertificateErrors)
                {
                    throw new ServiceResultException(new ServiceResult(
                        CertificateErrorReporting.GetClientStatusCode(result), result));
                }
            }

            public SignatureData? CreateSessionServerSignature(
                OperationContext context,
                Certificate instanceCertificate,
                Certificate? parsedClientCertificate,
                ByteString clientNonce,
                ByteString serverNonce)
            {
                return null;
            }

            public AdditionalParametersType? CreateSessionProcessAdditionalParameters(
                ISession session,
                ExtensionObject additionalHeader)
            {
                if (StatusCode.IsBad(CreateSessionParametersFault))
                {
                    throw new ServiceResultException(CreateSessionParametersFault);
                }
                return null;
            }

            public AdditionalParametersType? ActivateSessionProcessAdditionalParameters(
                ISession session,
                ExtensionObject additionalHeader)
            {
                ActivateSessionParameterCalls++;
                return ActivateSessionParameters;
            }

            public ValueTask SetSessionEndpointsAsync(
                CreateSessionResponse response,
                string? endpointUrl,
                CertificateEntry? serverCertificate,
                bool includeCertificate,
                bool includeCertificateChain,
                CancellationToken cancellationToken)
            {
                EndpointRequests++;
                EndpointUrls.Add(endpointUrl);
                response.ServerEndpoints = [];
                return default;
            }

            public ISecurityPolicyRegistry? SecurityPolicyRegistry => null;
        }

        /// <summary>
        /// An admission control that admits every request unless a refusal is set.
        /// </summary>
        private sealed class FakeAdmission : ISessionEstablishmentAdmission
        {
            public StatusCode Refusal { get; set; } = StatusCodes.Good;
            public int ReleasedLeases => m_released;
            public int Attempts { get; private set; }

            public ValueTask<IDisposable?> BeginSessionEstablishmentOrThrowAsync(
                SecureChannelContext channelContext,
                NodeId authenticationToken,
                RequestLifetime requestLifetime)
            {
                Attempts++;
                if (StatusCode.IsBad(Refusal))
                {
                    throw new ServiceResultException(Refusal);
                }
                return new ValueTask<IDisposable?>(new Lease(this));
            }

            private int m_released;

            private sealed class Lease(FakeAdmission owner) : IDisposable
            {
                public void Dispose()
                {
                    Interlocked.Increment(ref owner.m_released);
                }
            }
        }
    }
}
