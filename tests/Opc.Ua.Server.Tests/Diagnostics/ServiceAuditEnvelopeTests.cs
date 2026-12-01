// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.Diagnostics
{
    /// <summary>
    /// The service envelope of <see cref="StandardServer"/> audits a failed service once, with
    /// the event type OPC 10000-4 §6.5 assigns to its service set, and every audit event reaches
    /// the <see cref="IAuditEventSink"/>.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Auditing")]
    [NonParallelizable]
    public class ServiceAuditEnvelopeTests
    {
        private ServerFixture<AuditCaptureServer> m_fixture = null!;
        private AuditCaptureServer m_server = null!;
        private RequestHeader m_requestHeader = null!;
        private SecureChannelContext m_channel = null!;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_fixture = new ServerFixture<AuditCaptureServer>(t => new AuditCaptureServer(t));
            m_server = await m_fixture.StartAsync().ConfigureAwait(false);
            (m_requestHeader, m_channel) = await m_server.CreateAndActivateSessionAsync("audit-envelope")
                .ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_server != null)
            {
                await m_server.CloseSessionAsync(m_channel, m_requestHeader, true, RequestLifetime.None)
                    .ConfigureAwait(false);
            }
            if (m_fixture != null)
            {
                await m_fixture.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public void AuditingIsEnabledAndTheCaptureSinkIsInstalled()
        {
            var server = (ServerInternalData)m_server.CurrentInstance;
            Assert.That(server.Auditing, Is.True);
            Assert.That(server.AuditEventSink, Is.InstanceOf<CompositeAuditEventSink>());
        }

        /// <summary>
        /// Attribute (§6.5.8) and Method (§6.5.9) services: a service fault raises exactly one
        /// AuditEventType event with the service's SourceName and the caller's audit fields.
        /// </summary>
        [TestCase("Read", "Attribute/Read")]
        [TestCase("HistoryRead", "Attribute/HistoryRead")]
        [TestCase("Write", "Attribute/Write")]
        [TestCase("HistoryUpdate", "Attribute/HistoryUpdate")]
        [TestCase("Call", "Method/Call")]
        public async Task ServiceFaultRaisesOneGenericAuditEventAsync(string service, string sourceName)
        {
            RequestHeader header = NewRequestHeader();
            DateTime before = DateTime.UtcNow;

            ServiceResultException? fault = await Assert.ThrowsAsync<ServiceResultException>(
                () => InvokeWithNoOperationsAsync(service, header)).ConfigureAwait(false);

            Assert.That(fault!.StatusCode, Is.EqualTo(StatusCodes.BadNothingToDo));
            AuditEventState e = SingleEvent(header);
            Assert.That(e.GetType(), Is.EqualTo(typeof(AuditEventState)));
            AssertAuditFields(e, header, sourceName, status: false, before);
        }

        /// <summary>
        /// TransferSubscriptions (§6.5.10): a service fault raises exactly one AuditSessionEventType
        /// event whose SourceNode is the session.
        /// </summary>
        [Test]
        public async Task TransferSubscriptionsFaultRaisesOneSessionAuditEventAsync()
        {
            RequestHeader header = NewRequestHeader();
            DateTime before = DateTime.UtcNow;

            ServiceResultException? fault = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await m_server.TransferSubscriptionsAsync(
                    m_channel, header, default, false, RequestLifetime.None).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(fault!.StatusCode, Is.EqualTo(StatusCodes.BadNothingToDo));
            AuditEventState e = SingleEvent(header);
            Assert.That(e, Is.InstanceOf<AuditSessionEventState>());
            AssertAuditFields(e, header, "Session/TransferSubscriptions", status: false, before);
            Assert.That(e.SourceNode!.Value, Is.EqualTo(CurrentSession().Id));
            Assert.That(((AuditSessionEventState)e).SessionId!.Value, Is.EqualTo(CurrentSession().Id));
        }

        /// <summary>
        /// Session service set (§6.5.6): a failed CloseSession raises one AuditSessionEventType
        /// event with Status false; the envelope routes it by the request type.
        /// </summary>
        [Test]
        public void CloseSessionFaultRaisesOneSessionAuditEvent()
        {
            RequestHeader header = NewRequestHeader();
            OperationContext context = CreateOperationContext(header, RequestType.CloseSession);
            DateTime before = DateTime.UtcNow;

            m_server.ReportServiceFaultAudit(
                RequestType.CloseSession,
                context,
                new ServiceResultException(StatusCodes.BadInternalError));

            AuditEventState e = SingleEvent(header);
            Assert.That(e, Is.InstanceOf<AuditSessionEventState>());
            AssertAuditFields(e, header, "Session/CloseSession", status: false, before);
            Assert.That(((AuditSessionEventState)e).SessionId!.Value, Is.EqualTo(CurrentSession().Id));
        }

        /// <summary>
        /// The View, Query, MonitoredItem and Subscription services are not audited (§6.5.10), and
        /// NodeManagement and Cancel are audited by their own events, not by the generic one.
        /// </summary>
        [TestCase(RequestType.Browse)]
        [TestCase(RequestType.CreateMonitoredItems)]
        [TestCase(RequestType.Publish)]
        [TestCase(RequestType.AddNodes)]
        [TestCase(RequestType.Cancel)]
        public void ServicesWithoutGenericFailureAuditRaiseNothing(RequestType requestType)
        {
            RequestHeader header = NewRequestHeader();

            m_server.ReportServiceFaultAudit(
                requestType,
                CreateOperationContext(header, requestType),
                new ServiceResultException(StatusCodes.BadNothingToDo));

            Assert.That(EventsOf(header), Is.Empty);
        }

        /// <summary>
        /// A failed View service raises no audit event end to end.
        /// </summary>
        [Test]
        public async Task BrowseFaultRaisesNoAuditEventAsync()
        {
            RequestHeader header = NewRequestHeader();

            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await m_server.BrowseAsync(
                    m_channel, header, null, 0, default, RequestLifetime.None).ConfigureAwait(false));

            Assert.That(EventsOf(header), Is.Empty);
        }

        /// <summary>
        /// NodeManagement (§6.5.7): a failed AddNodes raises its specific AuditAddNodesEventType
        /// event, and only that one.
        /// </summary>
        [Test]
        public async Task AddNodesFaultRaisesOnlyTheSpecificAuditEventAsync()
        {
            RequestHeader header = NewRequestHeader();

            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await m_server.AddNodesAsync(m_channel, header, default, RequestLifetime.None)
                    .ConfigureAwait(false));

            AuditEventState e = SingleEvent(header);
            Assert.That(e, Is.InstanceOf<AuditAddNodesEventState>());
            Assert.That(e.Status!.Value, Is.False);
        }

        /// <summary>
        /// Session service set (§6.5.6): a successful Cancel raises one AuditCancelEventType event.
        /// </summary>
        [Test]
        public async Task CancelRaisesOneCancelAuditEventAsync()
        {
            RequestHeader header = NewRequestHeader();
            DateTime before = DateTime.UtcNow;

            await m_server.CancelAsync(m_channel, header, 4242, RequestLifetime.None).ConfigureAwait(false);

            AuditEventState e = SingleEvent(header);
            Assert.That(e, Is.InstanceOf<AuditCancelEventState>());
            Assert.That(((AuditCancelEventState)e).RequestHandle!.Value, Is.EqualTo(4242u));
            Assert.That(e.Status!.Value, Is.True);
            Assert.That(e.ActionTimeStamp!.Value.ToDateTime(), Is.GreaterThanOrEqualTo(before.AddSeconds(-1)));
        }

        /// <summary>
        /// A successful Read is not audited (§6.5.8 audits Write and HistoryUpdate only).
        /// </summary>
        [Test]
        public async Task SuccessfulReadRaisesNoAuditEventAsync()
        {
            RequestHeader header = NewRequestHeader();

            await m_server.ReadAsync(
                m_channel,
                header,
                0,
                TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = VariableIds.Server_ServerStatus_State, AttributeId = Attributes.Value }],
                RequestLifetime.None).ConfigureAwait(false);

            Assert.That(EventsOf(header), Is.Empty);
        }

        /// <summary>
        /// An audit event that a node manager reports as a plain event reaches the sink; an
        /// ordinary event does not.
        /// </summary>
        [Test]
        public void AuditEventsReportedAsEventsReachTheSink()
        {
            var server = (ServerInternalData)m_server.CurrentInstance;
            string auditEntryId = Guid.NewGuid().ToString();
            ISystemContext context = server.DefaultAuditContext;
            var audit = new AuditEventState(null);
            audit.Initialize(context, null, EventSeverity.Min, LocalizedText.From("audit"), true, DateTime.UtcNow);
            audit.SetChildValue(context, BrowseNames.ClientAuditEntryId, auditEntryId, false);
            var plain = new BaseEventState(null);
            plain.Initialize(context, null, EventSeverity.Min, LocalizedText.From("plain"));

            int before = m_server.Sink.Count;
            server.ReportEvent(context, plain);
            server.ReportEvent(context, audit);
            server.ReportEventAsync(context, audit).AsTask().GetAwaiter().GetResult();

            Assert.That(m_server.Sink.Snapshot().Skip(before).ToList(), Is.EqualTo(new[] { audit, audit }));
        }

        /// <summary>
        /// An audit event that reaches the server through two root notifiers within one
        /// publication is delivered to the sink once, as the Server object publishes it once; an
        /// independent publication of the same instance is delivered again.
        /// </summary>
        [Test]
        public async Task AuditEventThroughTwoRootNotifiersReachesTheSinkOnceAsync()
        {
            var server = (ServerInternalData)m_server.CurrentInstance;
            ISystemContext context = server.DefaultAuditContext;
            AuditEventState audit = NewAuditEvent(context);
            var source = new BaseObjectState(null) { NodeId = new NodeId(Guid.NewGuid()) };
            var rootA = new BaseObjectState(null) { NodeId = new NodeId(Guid.NewGuid()) };
            var rootB = new BaseObjectState(null) { NodeId = new NodeId(Guid.NewGuid()) };
            source.AddNotifier(context, ReferenceTypeIds.HasEventSource, true, rootA);
            source.AddNotifier(context, ReferenceTypeIds.HasEventSource, true, rootB);
            rootA.OnReportEvent = (c, _, e) => server.ReportEvent(c, e);
            rootB.OnReportEvent = (c, _, e) => server.ReportEvent(c, e);
            int before = m_server.Sink.Count;

            source.ReportEvent(context, audit);
            Assert.That(m_server.Sink.Count - before, Is.EqualTo(1), "One publication, one sink delivery.");

            source.ReportEvent(context, audit);
            Assert.That(m_server.Sink.Count - before, Is.EqualTo(2), "An independent publication is delivered.");

            rootA.OnReportEvent = null;
            rootB.OnReportEvent = null;
            rootA.OnReportEventAsync = (c, _, e, ct) => server.ReportEventAsync(c, e, ct);
            rootB.OnReportEventAsync = (c, _, e, ct) => server.ReportEventAsync(c, e, ct);
            await source.ReportEventAsync(context, audit).ConfigureAwait(false);
            Assert.That(m_server.Sink.Count - before, Is.EqualTo(3), "The asynchronous path delivers once too.");
        }

        /// <summary>
        /// ReportEventAsync of an audit event awaits the sinks of a composite instead of blocking
        /// (a sink that waits, as the address space does on a full event channel) and observes the
        /// caller's cancellation.
        /// </summary>
        [Test]
        public async Task ReportEventAsyncAwaitsCompositeSinksAndObservesCancellationAsync()
        {
            var server = (ServerInternalData)m_server.CurrentInstance;
            AuditEventState audit = NewAuditEvent(server.DefaultAuditContext);
            using var cts = new CancellationTokenSource();
            m_server.Sink.Block();
            Task report;
            try
            {
                report = server.ReportEventAsync(server.DefaultAuditContext, audit, cts.Token).AsTask();
                Assert.That(report.IsCompleted, Is.False, "A waiting sink must not block the caller.");

                cts.Cancel();
                Assert.That(
                    async () => await report.ConfigureAwait(false),
                    Throws.InstanceOf<OperationCanceledException>());
            }
            finally
            {
                m_server.Sink.Unblock();
            }
        }

        /// <summary>
        /// A failed session service names the user that sent the request, even when the session
        /// was reactivated under another user before the failure was audited.
        /// </summary>
        [Test]
        public void SessionFaultNamesTheUserCapturedWithTheRequest()
        {
            ISession current = CurrentSession();
            var identityToken = new UserNameIdentityToken { UserName = "alice" };
            var identity = new Mock<IUserIdentity>();
            identity.Setup(i => i.TokenType).Returns(UserTokenType.UserName);
            identity.Setup(i => i.DisplayName).Returns("alice");
            identity.Setup(i => i.TokenHandler).Returns(new UserNameIdentityTokenHandler(identityToken));
            var session = new Mock<ISession>();
            session.Setup(s => s.Id).Returns(current.Id);
            session.Setup(s => s.SecureChannelId).Returns(current.SecureChannelId);
            session.Setup(s => s.IdentityToken).Returns(new UserNameIdentityTokenHandler(identityToken));
            session.Setup(s => s.Identity).Returns(identity.Object);
            session.Setup(s => s.EffectiveIdentity).Returns(identity.Object);
            RequestHeader header = NewRequestHeader();
            var context = new OperationContext(
                header, m_channel, RequestType.CloseSession, RequestLifetime.None, session.Object);
            Assert.That(context.ClientUserId, Is.EqualTo("alice"));

            // the session is reactivated under another user while the request runs
            var reactivatedToken = new UserNameIdentityToken { UserName = "mallory" };
            var reactivated = new Mock<IUserIdentity>();
            reactivated.Setup(i => i.TokenType).Returns(UserTokenType.UserName);
            reactivated.Setup(i => i.TokenHandler).Returns(new UserNameIdentityTokenHandler(reactivatedToken));
            session.Setup(s => s.IdentityToken).Returns(new UserNameIdentityTokenHandler(reactivatedToken));
            session.Setup(s => s.Identity).Returns(reactivated.Object);
            session.Setup(s => s.EffectiveIdentity).Returns(reactivated.Object);

            m_server.ReportServiceFaultAudit(
                RequestType.CloseSession, context, new ServiceResultException(StatusCodes.BadInternalError));

            AuditEventState e = SingleEvent(header);
            Assert.That(e.ClientUserId!.Value, Is.EqualTo("alice"));
        }

        /// <summary>
        /// With auditing off, neither a failed service nor a reported audit event reaches the sink.
        /// </summary>
        [Test]
        public async Task NoAuditEventsWhenAuditingIsOffAsync()
        {
            var fixture = new ServerFixture<AuditCaptureServer>(t => new AuditCaptureServer(t));
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            fixture.Config.ServerConfiguration!.AuditingEnabled = false;
            AuditCaptureServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                Assert.That(server.CurrentInstance.Auditing, Is.False);
                (RequestHeader header, SecureChannelContext channel) =
                    await server.CreateAndActivateSessionAsync("audit-off").ConfigureAwait(false);

                await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await server.ReadAsync(
                        channel, header, 0, TimestampsToReturn.Neither, default, RequestLifetime.None)
                        .ConfigureAwait(false));
                await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await server.CallAsync(channel, header, default, RequestLifetime.None)
                        .ConfigureAwait(false));
                await server.CancelAsync(channel, header, 1, RequestLifetime.None).ConfigureAwait(false);
                var internalData = (ServerInternalData)server.CurrentInstance;
                internalData.ReportEvent(internalData.DefaultAuditContext, new AuditEventState(null));
                await server.CloseSessionAsync(channel, header, true, RequestLifetime.None).ConfigureAwait(false);

                Assert.That(server.Sink.Snapshot(), Is.Empty);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private static AuditEventState NewAuditEvent(ISystemContext context)
        {
            var audit = new AuditEventState(null);
            audit.Initialize(context, null, EventSeverity.Min, LocalizedText.From("audit"), true, DateTime.UtcNow);
            audit.SetChildValue(context, BrowseNames.ClientAuditEntryId, Guid.NewGuid().ToString(), false);
            return audit;
        }

        private RequestHeader NewRequestHeader()
        {
            return new RequestHeader
            {
                AuthenticationToken = m_requestHeader.AuthenticationToken,
                Timestamp = DateTime.UtcNow,
                TimeoutHint = 10000,
                AuditEntryId = Guid.NewGuid().ToString()
            };
        }

        private ISession CurrentSession()
        {
            return m_server.CurrentInstance.SessionManager.GetSession(m_requestHeader.AuthenticationToken)!;
        }

        private OperationContext CreateOperationContext(RequestHeader header, RequestType requestType)
        {
            return new OperationContext(header, m_channel, requestType, RequestLifetime.None, CurrentSession());
        }

        private List<AuditEventState> EventsOf(RequestHeader header)
        {
            return [.. m_server.Sink.Snapshot().Where(e => e.ClientAuditEntryId?.Value == header.AuditEntryId)];
        }

        private AuditEventState SingleEvent(RequestHeader header)
        {
            List<AuditEventState> events = EventsOf(header);
            Assert.That(events, Has.Count.EqualTo(1), "Exactly one audit event for the request.");
            return events[0];
        }

        private void AssertAuditFields(
            AuditEventState e,
            RequestHeader header,
            string sourceName,
            bool status,
            DateTime before)
        {
            ISession session = CurrentSession();
            Assert.Multiple(() =>
            {
                Assert.That(e.SourceName!.Value, Is.EqualTo(sourceName));
                Assert.That(e.Status!.Value, Is.EqualTo(status));
                Assert.That(e.ActionTimeStamp!.Value.ToDateTime(), Is.GreaterThanOrEqualTo(before.AddSeconds(-1)));
                Assert.That(e.ActionTimeStamp.Value.ToDateTime(), Is.LessThanOrEqualTo(DateTime.UtcNow.AddSeconds(1)));
                Assert.That(e.ServerId!.Value, Is.EqualTo(m_server.CurrentInstance.NamespaceUris.GetString(1)));
                Assert.That(e.ClientAuditEntryId!.Value, Is.EqualTo(header.AuditEntryId));
                Assert.That(e.ClientUserId?.Value, Is.EqualTo(ClientUserIdResolver.ResolveSession(session)));
            });
        }

        private Task InvokeWithNoOperationsAsync(string service, RequestHeader header)
        {
            switch (service)
            {
                case "Read":
                    return m_server.ReadAsync(
                        m_channel, header, 0, TimestampsToReturn.Neither, default, RequestLifetime.None).AsTask();
                case "HistoryRead":
                    return m_server.HistoryReadAsync(
                        m_channel,
                        header,
                        new ExtensionObject(new ReadRawModifiedDetails()),
                        TimestampsToReturn.Neither,
                        false,
                        default,
                        RequestLifetime.None).AsTask();
                case "Write":
                    return m_server.WriteAsync(m_channel, header, default, RequestLifetime.None).AsTask();
                case "HistoryUpdate":
                    return m_server.HistoryUpdateAsync(m_channel, header, default, RequestLifetime.None).AsTask();
                case "Call":
                    return m_server.CallAsync(m_channel, header, default, RequestLifetime.None).AsTask();
                default:
                    throw new ArgumentOutOfRangeException(nameof(service), service, null);
            }
        }

        /// <summary>
        /// A <see cref="StandardServer"/> that appends a capturing sink to the default one.
        /// </summary>
        public sealed class AuditCaptureServer : StandardServer
        {
            public AuditCaptureServer(ITelemetryContext telemetry)
                : base(telemetry)
            {
            }

            public CapturingAuditEventSink Sink { get; } = new();

            protected override IAuditEventSink CreateAuditEventSink(
                IServerInternal server,
                IAuditEventSink addressSpaceSink)
            {
                return CompositeAuditEventSink.Combine(addressSpaceSink, [Sink]);
            }
        }

        /// <summary>
        /// Records every audit event it receives. While blocked, an asynchronous report waits
        /// until it is unblocked or cancelled, as the address space waits on a full event channel.
        /// </summary>
        public sealed class CapturingAuditEventSink : IAsyncAuditEventSink
        {
            private readonly List<AuditEventState> m_events = [];
            private TaskCompletionSource<bool>? m_gate;

            public void Block()
            {
                Volatile.Write(ref m_gate, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            public void Unblock()
            {
                Interlocked.Exchange(ref m_gate, null)?.TrySetResult(true);
            }

            public async ValueTask ReportAuditEventAsync(
                ISystemContext context,
                AuditEventState e,
                CancellationToken cancellationToken = default)
            {
                TaskCompletionSource<bool>? gate = Volatile.Read(ref m_gate);
                if (gate != null)
                {
                    using (cancellationToken.Register(() => gate.TrySetCanceled(cancellationToken)))
                    {
                        await gate.Task.ConfigureAwait(false);
                    }
                }
                ReportAuditEvent(context, e);
            }

            public int Count
            {
                get
                {
                    lock (m_events)
                    {
                        return m_events.Count;
                    }
                }
            }

            public void ReportAuditEvent(ISystemContext context, AuditEventState e)
            {
                lock (m_events)
                {
                    m_events.Add(e);
                }
            }

            public List<AuditEventState> Snapshot()
            {
                lock (m_events)
                {
                    return [.. m_events];
                }
            }
        }
    }
}
