// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Identity;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.Tests.NodeManager;
using Opc.Ua.Tests;
using ServerSession = Opc.Ua.Server.Session;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Regression tests for session lifecycle defects: expiry and closing at request
    /// admission, activation racing a close, server-initiated terminations, cancellable
    /// teardown, diagnostics privilege ordering and shutdown.
    /// </summary>
    [TestFixture]
    [Category("Session")]
    public sealed class SessionLifecycleRegressionTests
    {
        private const string kChannelId = "lc-channel";
        private static readonly string[] s_timeoutAudit = ["Session/Timeout"];
        private static readonly string[] s_terminatedAudit = ["Session/Terminated"];

        /// <summary>
        /// Checks exact stock session membership before activation, after commit, and after removal.
        /// </summary>
        [Test]
        public async Task StockSessionMembershipFollowsRegistrationAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateSessionAsync().ConfigureAwait(false);
            ISession session = harness.Manager.GetSession(created.AuthenticationToken)!;
            Assert.That(SessionManager.ContainsRegisteredSession(harness.Manager, session), Is.True);

            await harness.ActivateAsync(created.AuthenticationToken).ConfigureAwait(false);
            Assert.That(SessionManager.ContainsRegisteredSession(harness.Manager, session), Is.True);
            var unrelated = new Mock<ISession>();
            unrelated.SetupGet(value => value.Id).Returns(session.Id);
            Assert.That(SessionManager.ContainsRegisteredSession(harness.Manager, unrelated.Object), Is.False);

            await harness.Manager.CloseSessionAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
            Assert.That(SessionManager.ContainsRegisteredSession(harness.Manager, session), Is.False);
        }

        /// <summary>
        /// Removes a stock session while a generation callback is in flight.
        /// </summary>
        [Test]
        public async Task StockSessionRemovedDuringGenerationCallbackIsNotBoundAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            ISession session = harness.Manager.GetSession(created.AuthenticationToken)!;
            NodeId sessionId = session.Id;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var manager = new Mock<IAsyncNodeManager>();
            manager.Setup(value => value.SessionActivatedAsync(
                    It.IsAny<OperationContext>(), sessionId, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    entered.TrySetResult(true);
                    return new ValueTask(release.Task);
                });
            var generation = new NodeManagerGeneration(
                new NodeManagerSlot(), 1, manager.Object, NodeManagerGenerationState.Live);
            var reconciler = new GenerationReconciler(harness.Server.Object);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<GenerationReconciler.SessionBinding?> activation = reconciler.ActivateSessionAsync(
                generation, session, timeout.Token).AsTask();
            try
            {
                await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                await harness.Manager.CloseSessionAsync(sessionId, timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                release.TrySetResult(true);
            }
            Assert.That(await activation.WaitAsync(timeout.Token).ConfigureAwait(false), Is.Null);
            Assert.That(generation.SessionBindings, Is.Empty);
            manager.Verify(value => value.SessionClosingAsync(
                It.IsAny<OperationContext>(), sessionId, false, It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Protocol activation dispatch only binds the exact session that the server validated.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task RegisteredActivationDispatchRequiresExactLiveSessionAsync(bool removeBeforeDispatch)
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            ISession session = harness.Manager.GetSession(created.AuthenticationToken)!;
            NodeId sessionId = session.Id;
            Mock<IServerInternal> dispatcherServer = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                dispatcherServer.SetupGet(value => value.SessionManager).Returns(harness.Manager);
                var manager = new Mock<IAsyncNodeManager>();
                await using MasterNodeManager master =
                    DeterministicServerMock.CreateMasterNodeManager(dispatcherServer, [manager.Object]);
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.ActivateSession, RequestLifetime.None);
                if (removeBeforeDispatch)
                {
                    await harness.Manager.CloseSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
                }

                await master.NotifyRegisteredSessionActivatedAsync(context, session, CancellationToken.None)
                    .ConfigureAwait(false);

                manager.Verify(value => value.SessionActivatedAsync(
                        It.Is<OperationContext>(operation => ReferenceEquals(operation.Session, session)),
                        sessionId, It.IsAny<CancellationToken>()),
                    removeBeforeDispatch ? Times.Never() : Times.Once());
                manager.Verify(value => value.SessionActivatedAsync(context, sessionId, It.IsAny<CancellationToken>()),
                    Times.Never);
                NodeManagerGeneration generation = master.Generations.GetOrCreate(manager.Object);
                if (removeBeforeDispatch)
                {
                    Assert.That(generation.SessionBindings, Is.Empty);
                }
                else
                {
                    Assert.That(generation.SessionBindings[sessionId].Binding?.Session, Is.SameAs(session));
                }
                Assert.That(generation.Gate.ActiveCount, Is.Zero);
            }
        }

        /// <summary>
        /// LC-1: a request arriving after the session timeout must not revive the
        /// session; it is rejected and the session is terminated as timed out.
        /// </summary>
        [Test]
        public async Task RequestOnExpiredSessionIsRejectedAndClosesTheSessionAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);

            harness.Clock.Advance(TimeSpan.FromSeconds(2));
            Assert.That(created.Session.HasExpired, Is.True);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await harness.ValidateAsync(created.AuthenticationToken, RequestType.Read)
                    .ConfigureAwait(false)))!;

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSessionClosed));
            Assert.That(harness.Manager.GetSession(created.AuthenticationToken), Is.Null);
            Assert.That(harness.Diagnostics.SessionTimeoutCount, Is.EqualTo(1u));
        }

        /// <summary>
        /// LC-1: a request at the boundary must not refresh the contact time of a
        /// session whose timeout has elapsed.
        /// </summary>
        [Test]
        public async Task RejectedRequestDoesNotReviveAnExpiredSessionAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            var session = (ServerSession)created.Session;
            var channel = new SecureChannelContext(kChannelId, harness.Endpoint, RequestEncoding.Binary);

            harness.Clock.Advance(TimeSpan.FromSeconds(2));

            Assert.That(
                () => session.ValidateRequest(
                    new RequestHeader { AuthenticationToken = created.AuthenticationToken },
                    channel,
                    RequestType.Read),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo((StatusCode)StatusCodes.BadSessionClosed));
            Assert.That(session.HasExpired, Is.True, "A rejected request must not refresh the contact time.");
        }

        /// <summary>
        /// LC-1: request validation refreshes the contact time without a lock. A request
        /// that read the clock before the session monitor observed the expiry must still
        /// not refresh the contact time afterwards and revive the session.
        /// </summary>
        [Test]
        public async Task RequestRacingObservedExpiryDoesNotReviveTheSessionAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            var session = (ServerSession)created.Session;
            var channel = new SecureChannelContext(kChannelId, harness.Endpoint, RequestEncoding.Binary);
            harness.Clock.Advance(TimeSpan.FromMilliseconds(900));
            bool? expiredInRace = null;

            // The request reads the clock (900 ms, not expired); before it refreshes the
            // contact time the timeout elapses and the monitor observes the expiry.
            harness.Clock.AfterNextTimestamp(() =>
            {
                harness.Clock.Advance(TimeSpan.FromMilliseconds(200));
                expiredInRace = session.HasExpired;
            });

            Assert.That(
                () => session.ValidateRequest(
                    new RequestHeader { AuthenticationToken = created.AuthenticationToken },
                    channel,
                    RequestType.Read),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo((StatusCode)StatusCodes.BadSessionClosed));
            Assert.That(expiredInRace, Is.True);
            Assert.That(session.HasExpired, Is.True, "An observed expiry must stay observed.");
        }

        /// <summary>
        /// The request counters are updated without the diagnostics lock and applied when
        /// the diagnostics are read: concurrent requests must all be counted exactly once,
        /// and a reader never sees a count go backwards.
        /// </summary>
        [Test]
        public async Task ConcurrentRequestsAreCountedExactlyAsync()
        {
            const int kThreads = 8;
            const int kRequests = 2000;
            const int kRejected = 100;
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            var session = (ServerSession)created.Session;
            var channel = new SecureChannelContext(kChannelId, harness.Endpoint, RequestEncoding.Binary);
            var otherChannel = new SecureChannelContext("other-channel", harness.Endpoint, RequestEncoding.Binary);
            var header = new RequestHeader { AuthenticationToken = created.AuthenticationToken };
            (uint Total, uint Read) baseline = session.ReadDiagnostics(
                d => (d.TotalRequestCount.TotalCount, d.ReadCount.TotalCount));

            using var stop = new CancellationTokenSource();
            Task<bool> reader = Task.Run(() =>
            {
                uint last = 0;
                while (!stop.IsCancellationRequested)
                {
                    (uint total, bool consistent) = session.ReadDiagnostics(d => (
                        d.TotalRequestCount.TotalCount,
                        d.WriteCount.ErrorCount <= d.WriteCount.TotalCount &&
                            d.UnauthorizedRequestCount <= d.TotalRequestCount.ErrorCount));
                    if (total < last || !consistent)
                    {
                        return false;
                    }
                    last = total;
                }
                return true;
            });
            var workers = new Task[kThreads];
            for (int ii = 0; ii < kThreads; ii++)
            {
                workers[ii] = Task.Run(() =>
                {
                    for (int jj = 0; jj < kRequests; jj++)
                    {
                        session.ValidateRequest(header, channel, (jj & 1) == 0 ? RequestType.Read : RequestType.Browse);
                    }
                    for (int jj = 0; jj < kRejected; jj++)
                    {
                        Assert.Throws<ServiceResultException>(
                            () => session.ValidateRequest(header, otherChannel, RequestType.Write));
                    }
                });
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
            stop.Cancel();
            Assert.That(await reader.ConfigureAwait(false), Is.True,
                "The total request count went backwards, or an error was counted without its request.");

            session.ReadDiagnostics(d =>
            {
                Assert.That(d.TotalRequestCount.TotalCount - baseline.Total,
                    Is.EqualTo((uint)(kThreads * (kRequests + kRejected))));
                Assert.That(d.TotalRequestCount.ErrorCount, Is.EqualTo((uint)(kThreads * kRejected)));
                Assert.That(d.UnauthorizedRequestCount, Is.EqualTo((uint)(kThreads * kRejected)));
                Assert.That(d.ReadCount.TotalCount - baseline.Read, Is.EqualTo((uint)(kThreads * kRequests / 2)));
                Assert.That(d.ReadCount.ErrorCount, Is.Zero);
                Assert.That(d.BrowseCount.TotalCount, Is.EqualTo((uint)(kThreads * kRequests / 2)));
                Assert.That(d.WriteCount.TotalCount, Is.EqualTo((uint)(kThreads * kRejected)));
                Assert.That(d.WriteCount.ErrorCount, Is.EqualTo((uint)(kThreads * kRejected)));
                return true;
            });
        }

        /// <summary>
        /// Without a diagnostics reader nothing applies the pending request counts, so the
        /// recording request folds them before a packed field could carry into the next:
        /// more rejected requests than the error field holds must still be counted exactly.
        /// </summary>
        [Test]
        public async Task PendingCountsFoldBeforeTheyOverflowWithoutAReaderAsync()
        {
            const int kRejected = 70_000;
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            var session = (ServerSession)created.Session;
            var otherChannel = new SecureChannelContext("other-channel", harness.Endpoint, RequestEncoding.Binary);
            var header = new RequestHeader { AuthenticationToken = created.AuthenticationToken };
            uint baseline = session.ReadDiagnostics(d => d.TotalRequestCount.TotalCount);

            for (int ii = 0; ii < kRejected; ii++)
            {
                try
                {
                    session.ValidateRequest(header, otherChannel, RequestType.Write);
                }
                catch (ServiceResultException)
                {
                }
            }

            session.ReadDiagnostics(d =>
            {
                Assert.That(d.TotalRequestCount.TotalCount - baseline, Is.EqualTo((uint)kRejected));
                Assert.That(d.TotalRequestCount.ErrorCount, Is.EqualTo((uint)kRejected));
                Assert.That(d.UnauthorizedRequestCount, Is.EqualTo((uint)kRejected));
                Assert.That(d.WriteCount.TotalCount, Is.EqualTo((uint)kRejected));
                Assert.That(d.WriteCount.ErrorCount, Is.EqualTo((uint)kRejected));
                return true;
            });
        }

        /// <summary>
        /// A request its service rejects after the session admitted it is an error of the
        /// session (OPC 10000-5 12.13), and an unauthorized request when access was denied
        /// (OPC 10000-5 12.11); the request itself is counted once.
        /// </summary>
        [Test]
        public async Task RejectedServiceRequestsCountAsSessionErrorsAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            var session = (ServerSession)created.Session;
            var channel = new SecureChannelContext(kChannelId, harness.Endpoint, RequestEncoding.Binary);
            var header = new RequestHeader { AuthenticationToken = created.AuthenticationToken };
            (uint Total, uint Errors, uint Unauthorized, uint Read) baseline = session.ReadDiagnostics(d => (
                d.TotalRequestCount.TotalCount,
                d.TotalRequestCount.ErrorCount,
                d.UnauthorizedRequestCount,
                d.ReadCount.TotalCount));

            session.ValidateRequest(header, channel, RequestType.Read);
            session.UpdateRejectedRequestCounters(RequestType.Read, StatusCodes.BadNothingToDo);
            session.ValidateRequest(header, channel, RequestType.Write);
            session.UpdateRejectedRequestCounters(RequestType.Write, StatusCodes.BadUserAccessDenied);

            session.ReadDiagnostics(d =>
            {
                Assert.That(d.TotalRequestCount.TotalCount - baseline.Total, Is.EqualTo(2u));
                Assert.That(d.TotalRequestCount.ErrorCount - baseline.Errors, Is.EqualTo(2u));
                Assert.That(d.UnauthorizedRequestCount - baseline.Unauthorized, Is.EqualTo(1u));
                Assert.That(d.ReadCount.TotalCount - baseline.Read, Is.EqualTo(1u));
                Assert.That(d.ReadCount.ErrorCount, Is.EqualTo(1u));
                Assert.That(d.WriteCount.TotalCount, Is.EqualTo(1u));
                Assert.That(d.WriteCount.ErrorCount, Is.EqualTo(1u));
                return true;
            });
        }

        /// <summary>
        /// The expiry checks read the session timeout without the diagnostics lock; a
        /// timeout changed through UpdateDiagnostics must still take effect for them.
        /// </summary>
        [Test]
        public async Task SessionTimeoutChangedThroughDiagnosticsAppliesToExpiryAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            var session = (ServerSession)created.Session;
            var channel = new SecureChannelContext(kChannelId, harness.Endpoint, RequestEncoding.Binary);

            session.UpdateDiagnostics(d => d.ActualSessionTimeout = 5_000);
            harness.Clock.Advance(TimeSpan.FromSeconds(2));
            Assert.That(session.HasExpired, Is.False);
            session.ValidateRequest(
                new RequestHeader { AuthenticationToken = created.AuthenticationToken },
                channel,
                RequestType.Read);

            session.UpdateDiagnostics(d => d.ActualSessionTimeout = 1_000);
            harness.Clock.Advance(TimeSpan.FromSeconds(2));
            Assert.That(session.HasExpired, Is.True);
        }

        /// <summary>
        /// LC-1 / LC-2: a session that is being closed admits no new requests.
        /// </summary>
        [Test]
        public async Task RequestOnClosingSessionIsRejectedAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            Assert.That(((ServerSession)created.Session).MarkClosing(), Is.True);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await harness.ValidateAsync(created.AuthenticationToken, RequestType.Read)
                    .ConfigureAwait(false)))!;

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSessionClosed));
            Assert.That(harness.Diagnostics.SessionTimeoutCount, Is.Zero, "A closing session is not a timeout.");
        }

        /// <summary>
        /// LC-3: ActivateSession on a session that a timeout or termination has started
        /// closing must fail instead of returning Good for a session about to be removed.
        /// </summary>
        [Test]
        public async Task ActivateSessionOnClosingSessionFailsAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            Assert.That(((ServerSession)created.Session).MarkClosing(), Is.True);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await harness.ActivateAsync(created.AuthenticationToken).ConfigureAwait(false)))!;

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSessionClosed));
        }

        /// <summary>
        /// LC-7: a request before ActivateSession makes the server terminate the session
        /// through the regular close path, counted in SessionAbortCount.
        /// </summary>
        [Test]
        public async Task RequestBeforeActivationTerminatesAndCountsAnAbortAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateSessionAsync().ConfigureAwait(false);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await harness.ValidateAsync(created.AuthenticationToken, RequestType.Read)
                    .ConfigureAwait(false)))!;

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSessionNotActivated));
            harness.Server.Verify(
                s => s.CloseSessionAsync(It.IsAny<OperationContext>(), created.SessionId, false, It.IsAny<CancellationToken>()),
                Times.Once);
            Assert.That(harness.Manager.GetSession(created.AuthenticationToken), Is.Null);
            Assert.That(harness.Diagnostics.SessionAbortCount, Is.EqualTo(1u));
        }

        /// <summary>
        /// LC-8: once the session is removed its teardown is not cancellable, so the
        /// SessionDiagnostics node is always deleted.
        /// </summary>
        [Test]
        public async Task CloseSessionDeletesDiagnosticsWithAnUncancellableTokenAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            using var cts = new CancellationTokenSource();

            await harness.Manager.CloseSessionAsync(created.SessionId, cts.Token).ConfigureAwait(false);

            Assert.That(harness.DeleteTokens, Has.Count.EqualTo(1));
            Assert.That(harness.DeleteTokens[0].CanBeCanceled, Is.False);
            Assert.That(harness.Diagnostics.CurrentSessionCount, Is.Zero);
        }

        /// <summary>
        /// LC-9: the stale identity is re-evaluated before the return-diagnostics
        /// privilege is decided.
        /// </summary>
        [Test]
        public async Task StaleIdentityIsReevaluatedBeforeDiagnosticsPrivilegeAsync()
        {
            using var harness = new Harness(recordOrder: true);
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            harness.Order.Clear();

            // the re-evaluation grants SecurityAdmin; the privilege decided after it reflects the grant.
            using OperationContext context = await harness.ValidateAsync(
                created.AuthenticationToken,
                RequestType.Read,
                (uint)DiagnosticsMasks.ServiceAdditionalInfo).ConfigureAwait(false);

            Assert.That(harness.Order, Has.Count.EqualTo(1));
            Assert.That(harness.Order[0], Is.EqualTo("reevaluate"));
            Assert.That(
                context.DiagnosticsMask & DiagnosticsMasks.UserPermissionAdditionalInfo,
                Is.EqualTo(DiagnosticsMasks.UserPermissionAdditionalInfo));
        }

        [Test]
        public async Task ConfigureNewSessionRequestsTheSessionIdAsync()
        {
            var requested = new NodeId(Guid.NewGuid(), 1);
            using var harness = new Harness(createManager: (server, configuration, clock) =>
                new ConfiguringSessionManager(server, configuration, clock, requested));

            CreateSessionResult created = await harness.CreateSessionAsync().ConfigureAwait(false);

            // the server diagnostics receives the requested id; this test double assigns its own.
            Assert.That(((ServerSession)created.Session).RequestedId, Is.EqualTo(requested));
        }

        [Test]
        public async Task ConfigureNewSessionTimeoutIsReportedToTheClientAsync()
        {
            using var harness = new Harness(createManager: (server, configuration, clock) =>
                new ConfiguringSessionManager(server, configuration, clock, NodeId.Null, sessionTimeout: 12_345));

            CreateSessionResult created = await harness.CreateSessionAsync().ConfigureAwait(false);

            Assert.That(created.RevisedSessionTimeout, Is.EqualTo(12_345));
        }

        [Test]
        public async Task ConfigureNewSessionCannotReplaceTheAuthenticationTokenAsync()
        {
            using var harness = new Harness(createManager: (server, configuration, clock) =>
                new ConfiguringSessionManager(
                    server, configuration, clock, NodeId.Null, authenticationToken: new NodeId(Guid.NewGuid())));

            ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(
                () => harness.CreateSessionAsync()).ConfigureAwait(false);

            Assert.That(ex?.StatusCode, Is.EqualTo(StatusCodes.BadInternalError));
            Assert.That(harness.Manager.GetSessions(), Is.Empty);
        }

        [Test]
        public async Task WrapContinuationPointsExposesTheWrapperAsync()
        {
            using var harness = new Harness(createManager: (server, configuration, clock) =>
                new WrappingSessionManager(server, configuration, clock, leadsToBuiltIn: true));

            CreateSessionResult created = await harness.CreateSessionAsync().ConfigureAwait(false);

            var session = (ServerSession)created.Session;
            Assert.That(session.ContinuationPoints, Is.InstanceOf<ForwardingContinuationPoints>());
            Assert.That(
                ((IDelegatingSessionContinuationPoints)session.ContinuationPoints).InnerContinuationPoints,
                Is.SameAs(session.HistoryContinuationPoints));
        }

        [Test]
        public async Task WrapContinuationPointsRefusesAStoreOfItsOwnAsync()
        {
            using var harness = new Harness(createManager: (server, configuration, clock) =>
                new WrappingSessionManager(server, configuration, clock, leadsToBuiltIn: false));

            await Assert.ThrowsAsync<ArgumentException>(() => harness.CreateSessionAsync()).ConfigureAwait(false);
            Assert.That(harness.Manager.GetSessions(), Is.Empty);
        }

        [Test]
        public async Task SessionOfAnotherTypeIsNeitherRegisteredNorAuthorizedNorClaimedAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            var foreign = new Mock<ISession>();
            foreign.SetupGet(s => s.Id).Returns(created.SessionId);
            foreign.SetupGet(s => s.EffectiveIdentity).Returns(created.Session.EffectiveIdentity);

            Assert.Multiple(() =>
            {
                Assert.That(ServerSession.Resolve(foreign.Object), Is.Null);
                Assert.That(NotificationAuthorization.Capture(foreign.Object), Is.Null);
                Assert.That(
                    NotificationAuthorization.IsCurrent(
                        foreign.Object, NotificationAuthorization.Capture(created.Session)),
                    Is.False);
                Assert.That(SessionTermination.TryClaimClose(foreign.Object), Is.False);
                Assert.That(SessionManager.TryGetRegistration(harness.Manager, foreign.Object, out bool foreignRegistered), Is.True);
                Assert.That(foreignRegistered, Is.False);
                Assert.That(SessionManager.TryGetRegistration(harness.Manager, created.Session, out bool registered), Is.True);
                Assert.That(registered, Is.True);
                Assert.That(NotificationAuthorization.Capture(created.Session), Is.Not.Null);
            });
        }

        /// <summary>
        /// LC-10: sessions still open at shutdown are closed like any other session.
        /// </summary>
        [Test]
        public async Task ShutdownClosesRemainingSessionsAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            int closing = 0;
            harness.Manager.SessionClosing += (_, _) => Interlocked.Increment(ref closing);

            await harness.Manager.ShutdownAsync().ConfigureAwait(false);

            Assert.That(harness.Manager.GetSession(created.AuthenticationToken), Is.Null);
            Assert.That(closing, Is.EqualTo(1));
            Assert.That(harness.DeleteTokens, Has.Count.EqualTo(1), "The SessionDiagnostics node is removed.");
            Assert.That(harness.Diagnostics.CurrentSessionCount, Is.Zero);
        }

        /// <summary>
        /// A session still open at shutdown is terminated by the server and audited once,
        /// after its close completed and the session monitor stopped (OPC 10000-5 6.4.7).
        /// </summary>
        [Test]
        public async Task ShutdownAuditsEachRemainingSessionOnceAsync()
        {
            using var harness = new Harness(auditing: true);
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            int closingAtAudit = -1;
            int closing = 0;
            harness.Manager.SessionClosing += (_, _) => Interlocked.Increment(ref closing);
            harness.Server.Setup(s => s.ReportAuditEvent(It.IsAny<ISystemContext>(), It.IsAny<AuditEventState>()))
                .Callback<ISystemContext, AuditEventState>((_, e) =>
                {
                    lock (harness.Audits)
                    {
                        closingAtAudit = Volatile.Read(ref closing);
                        harness.Audits.Add(e.SourceName?.Value ?? string.Empty);
                    }
                });
            harness.Audits.Clear();

            await harness.Manager.ShutdownAsync().ConfigureAwait(false);

            Assert.That(harness.Audits, Is.EqualTo(s_terminatedAudit));
            Assert.That(closingAtAudit, Is.EqualTo(1), "The termination is audited after the close.");
            Assert.That(created.Session.IsClosing, Is.True);
        }

        /// <summary>
        /// A session that another close (a client close or a timeout) claimed before shutdown
        /// is audited by that close, not again as terminated by the shutdown.
        /// </summary>
        [Test]
        public async Task ShutdownDoesNotAuditASessionAnotherCloseClaimedAsync()
        {
            using var harness = new Harness(auditing: true);
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            Assert.That(((ServerSession)created.Session).MarkClosing(), Is.True);
            harness.Audits.Clear();

            await harness.Manager.ShutdownAsync().ConfigureAwait(false);

            Assert.That(harness.Audits, Is.Empty);
            Assert.That(harness.Manager.GetSession(created.AuthenticationToken), Is.Null);
        }

        /// <summary>
        /// LC-6: requests rejected by session validation are counted in the server's
        /// RejectedRequestsCount, security rejections also in SecurityRejectedRequestsCount.
        /// </summary>
        [Test]
        public async Task ValidationRejectionsAreCountedInServerDiagnosticsAsync()
        {
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            var fixture = new Opc.Ua.Server.TestFramework.ServerFixture<SessionManagerExpiryTests.ExpiringSessionServer>(
                t => new SessionManagerExpiryTests.ExpiringSessionServer(t, clock));
            SessionManagerExpiryTests.ExpiringSessionServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                (RequestHeader requestHeader, SecureChannelContext secureChannelContext) =
                    await Opc.Ua.Server.TestFramework.ServerFixtureUtils
                        .CreateAndActivateSessionAsync(server, "RejectedCount")
                        .ConfigureAwait(false);
                var serverInternal = (ServerInternalData)server.CurrentInstance;
                uint rejectedBefore = serverInternal.ServerDiagnostics.RejectedRequestsCount;
                uint securityRejectedBefore = serverInternal.ServerDiagnostics.SecurityRejectedRequestsCount;
                ArrayOf<ReadValueId> nodesToRead =
                [
                    new ReadValueId
                    {
                        NodeId = VariableIds.Server_ServerStatus_State,
                        AttributeId = Attributes.Value
                    }
                ];

                // A token replayed from a different SecureChannel.
                var otherChannel = new SecureChannelContext(
                    "other-channel",
                    secureChannelContext.EndpointDescription,
                    RequestEncoding.Binary);
                ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await server.ReadAsync(
                        otherChannel,
                        new RequestHeader { AuthenticationToken = requestHeader.AuthenticationToken },
                        0,
                        TimestampsToReturn.Neither,
                        nodesToRead,
                        RequestLifetime.None).ConfigureAwait(false)))!;
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecureChannelIdInvalid));

                Assert.That(
                    serverInternal.ServerDiagnostics.RejectedRequestsCount,
                    Is.EqualTo(rejectedBefore + 1));
                Assert.That(
                    serverInternal.ServerDiagnostics.SecurityRejectedRequestsCount,
                    Is.EqualTo(securityRejectedBefore + 1));

                await Opc.Ua.Server.TestFramework.ServerFixtureUtils
                    .CloseSessionAsync(server, secureChannelContext, requestHeader, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// K16: through ServerInternalData, concurrent terminations of one session close,
        /// count and audit it once, and terminating a session that another close has
        /// already claimed, or that no longer exists, counts nothing.
        /// </summary>
        [Test]
        public async Task TerminateSessionThroughServerInternalDataCountsOnceAsync()
        {
            var fixture = new Opc.Ua.Server.TestFramework.ServerFixture<StandardServer>(t => new StandardServer(t));
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                var serverInternal = (ServerInternalData)server.CurrentInstance;
                Microsoft.Extensions.Logging.ILogger logger =
                    serverInternal.Telemetry.CreateLogger<SessionLifecycleRegressionTests>();
                await Opc.Ua.Server.TestFramework.ServerFixtureUtils
                    .CreateAndActivateSessionAsync(server, "Terminate1")
                    .ConfigureAwait(false);
                await Opc.Ua.Server.TestFramework.ServerFixtureUtils
                    .CreateAndActivateSessionAsync(server, "Terminate2")
                    .ConfigureAwait(false);
                ISession[] sessions = [.. serverInternal.SessionManager.GetSessions()];
                Assert.That(sessions, Has.Length.EqualTo(2));
                uint abortsBefore = serverInternal.ServerDiagnostics.SessionAbortCount;

                await Task.WhenAll(
                    serverInternal.TerminateSessionAsync(sessions[0].Id, false, logger).AsTask(),
                    serverInternal.TerminateSessionAsync(sessions[0].Id, false, logger).AsTask())
                    .ConfigureAwait(false);
                await serverInternal.TerminateSessionAsync(sessions[0].Id, false, logger).ConfigureAwait(false);

                Assert.That(sessions[0].IsClosing, Is.True);
                Assert.That(serverInternal.SessionManager.GetSessions(), Does.Not.Contain(sessions[0]));
                Assert.That(serverInternal.ServerDiagnostics.SessionAbortCount, Is.EqualTo(abortsBefore + 1));

                // Another close has claimed the second session: the termination stays out of it.
                Assert.That(((ServerSession)sessions[1]).MarkClosing(), Is.True);
                await serverInternal.TerminateSessionAsync(sessions[1].Id, false, logger).ConfigureAwait(false);
                Assert.That(serverInternal.ServerDiagnostics.SessionAbortCount, Is.EqualTo(abortsBefore + 1));
                await Opc.Ua.Server.SessionManager.Require(serverInternal.SessionManager).CloseSessionAsync(sessions[1].Id).ConfigureAwait(false);
                Assert.That(serverInternal.SessionManager.GetSessions(), Is.Empty);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// K17: a never-activated session whose timeout has also elapsed is closed as a
        /// timeout, counted and audited once, not as an abort.
        /// </summary>
        [Test]
        public async Task RequestOnExpiredNeverActivatedSessionIsCountedAsATimeoutAsync()
        {
            using var harness = new Harness(auditing: true);
            CreateSessionResult created = await harness.CreateSessionAsync().ConfigureAwait(false);
            harness.Clock.Advance(TimeSpan.FromSeconds(2));

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await harness.ValidateAsync(created.AuthenticationToken, RequestType.Read)
                    .ConfigureAwait(false)))!;

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSessionNotActivated));
            Assert.That(harness.Manager.GetSession(created.AuthenticationToken), Is.Null);
            Assert.That(harness.Diagnostics.SessionTimeoutCount, Is.EqualTo(1u));
            Assert.That(harness.Diagnostics.SessionAbortCount, Is.Zero);
            Assert.That(harness.Audits, Is.EqualTo(s_timeoutAudit));
        }

        /// <summary>
        /// K17: a session that another close has already claimed is not also counted
        /// and audited as a timeout when its expiry is observed.
        /// </summary>
        [Test]
        public async Task ExpiryOfAClosingSessionIsNotCountedAsATimeoutAsync()
        {
            using var harness = new Harness(auditing: true);
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            harness.Audits.Clear();
            Assert.That(((ServerSession)created.Session).MarkClosing(), Is.True);
            harness.Clock.Advance(TimeSpan.FromSeconds(2));

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await harness.ActivateAsync(created.AuthenticationToken).ConfigureAwait(false)))!;

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSessionClosed));
            Assert.That(harness.Diagnostics.SessionTimeoutCount, Is.Zero);
            Assert.That(harness.Audits, Is.Empty);
        }

        /// <summary>
        /// K4: closing the oldest non-activated session at the cap (Part 4 5.7.2.1) is a
        /// termination by the server: counted in SessionAbortCount and audited once.
        /// </summary>
        [Test]
        public async Task CapEvictionIsCountedAndAuditedOnceAsync()
        {
            using var harness = new Harness(maxSessionCount: 1, auditing: true);
            CreateSessionResult first = await harness.CreateSessionAsync().ConfigureAwait(false);

            CreateSessionResult second = await harness.CreateSessionAsync().ConfigureAwait(false);

            Assert.That(harness.Manager.GetSession(first.AuthenticationToken), Is.Null);
            Assert.That(harness.Manager.GetSession(second.AuthenticationToken), Is.Not.Null);
            Assert.That(harness.Diagnostics.SessionAbortCount, Is.EqualTo(1u));
            Assert.That(harness.Audits, Is.EqualTo(s_terminatedAudit));
        }

        /// <summary>
        /// K5 / K6: a session whose ActivateSession is in flight is not evicted at the
        /// cap. CreateSession neither waits for the (possibly slow) authentication nor
        /// turns the activation into a Good response for a session it then closes.
        /// </summary>
        [Test]
        public async Task CapEvictionSkipsASessionWithAnActivationInFlightAsync()
        {
            using var harness = new Harness(maxSessionCount: 1);
            CreateSessionResult first = await harness.CreateSessionAsync().ConfigureAwait(false);
            harness.Authenticator.Gate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Task activation = harness.ActivateAsync(first.AuthenticationToken);
            Assert.That(
                await Task.WhenAny(harness.Authenticator.Entered.Task, Task.Delay(TimeSpan.FromSeconds(10)))
                    .ConfigureAwait(false),
                Is.SameAs(harness.Authenticator.Entered.Task));

            Task<CreateSessionResult> create = harness.CreateSessionAsync();
            Task completed = await Task.WhenAny(create, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
            harness.Authenticator.Gate.TrySetResult(true);

            Assert.That(completed, Is.SameAs(create), "CreateSession waited for the activation.");
            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(async () => await create.ConfigureAwait(false)))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadTooManySessions));
            await activation.ConfigureAwait(false);
            Assert.That(first.Session.Activated, Is.True);
            Assert.That(harness.Manager.GetSession(first.AuthenticationToken), Is.SameAs(first.Session));
        }

        /// <summary>
        /// SWEEP-2: CloseSession on a session whose timeout elapsed before the session
        /// monitor swept it is the client's close, not a timeout: it is admitted so the
        /// requested DeleteSubscriptions is honoured. Other requests are still rejected.
        /// </summary>
        [Test]
        public async Task CloseSessionOnAnExpiredSessionIsAdmittedAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            harness.Clock.Advance(TimeSpan.FromSeconds(2));

            using OperationContext context = await harness.ValidateAsync(
                created.AuthenticationToken,
                RequestType.CloseSession).ConfigureAwait(false);

            Assert.That(context.Session, Is.SameAs(created.Session));
            Assert.That(harness.Diagnostics.SessionTimeoutCount, Is.Zero);
        }

        /// <summary>
        /// SWEEP-2: CloseSession on a session that is already closing is still rejected.
        /// </summary>
        [Test]
        public async Task CloseSessionOnAClosingSessionIsRejectedAsync()
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateActivatedSessionAsync().ConfigureAwait(false);
            Assert.That(((ServerSession)created.Session).MarkClosing(), Is.True);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await harness.ValidateAsync(created.AuthenticationToken, RequestType.CloseSession)
                    .ConfigureAwait(false)))!;

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSessionClosed));
        }

        /// <summary>
        /// PR review 4168294597: the session manager records that the client
        /// certificate's validation error was accepted before it publishes the Session,
        /// so a derived manager (e.g. one mirroring the Session after the base
        /// CreateSessionAsync returns) never reads it as validated.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AcceptedCertificateErrorIsRecordedBeforeTheSessionIsPublishedAsync(bool errorAccepted)
        {
            using var harness = new Harness();
            CreateSessionResult created = await harness.CreateSessionAsync(certificateErrorAccepted: errorAccepted)
                .ConfigureAwait(false);

            Assert.That(ClientCertificateProvenance.IsValidated(created.Session), Is.EqualTo(!errorAccepted));
        }

        /// <summary>
        /// PR review 4168294669: a CreateSession that is rejected with Bad_NonceInvalid
        /// for reusing another Session's clientNonce does not close the oldest
        /// non-activated Session at the cap to make room for itself.
        /// </summary>
        [Test]
        public async Task DuplicateClientNonceAtCapDoesNotEvictAsync()
        {
            using var harness = new Harness(maxSessionCount: 2, securityMode: MessageSecurityMode.SignAndEncrypt);
            ByteString firstNonce = Nonce.CreateRandomNonceData(32).ToByteString();
            ByteString secondNonce = Nonce.CreateRandomNonceData(32).ToByteString();
            CreateSessionResult first = await harness.CreateSessionAsync(firstNonce).ConfigureAwait(false);
            CreateSessionResult second = await harness.CreateSessionAsync(secondNonce).ConfigureAwait(false);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await harness.CreateSessionAsync(secondNonce).ConfigureAwait(false)))!;

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadNonceInvalid));
            Assert.That(harness.Manager.GetSession(first.AuthenticationToken), Is.SameAs(first.Session));
            Assert.That(harness.Manager.GetSession(second.AuthenticationToken), Is.SameAs(second.Session));
            Assert.That(first.Session.IsClosing, Is.False);
            Assert.That(harness.Diagnostics.SessionAbortCount, Is.Zero);
        }

        /// <summary>
        /// Accepts anonymous tokens like <see cref="AnonymousAuthenticator"/>, optionally
        /// holding the authentication until the test opens the gate.
        /// </summary>
        private sealed class GatedAnonymousAuthenticator : IUserTokenAuthenticator
        {
            public UserTokenType TokenType => UserTokenType.Anonymous;

            public string? IssuedTokenProfileUri => null;

            public TaskCompletionSource<bool>? Gate { get; set; }

            public TaskCompletionSource<bool> Entered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public async ValueTask<AuthenticationResult> AuthenticateAsync(
                AuthenticationContext context,
                CancellationToken ct = default)
            {
                Entered.TrySetResult(true);
                if (Gate is TaskCompletionSource<bool> gate)
                {
                    await gate.Task.ConfigureAwait(false);
                }
                return await m_inner.AuthenticateAsync(context, ct).ConfigureAwait(false);
            }

            private readonly AnonymousAuthenticator m_inner = new();
        }

        /// <summary>
        /// A fake clock that can run a callback right after the next timestamp was read,
        /// i.e. between a caller reading the clock and acting on the value.
        /// </summary>
        private sealed class HookClock : FakeTimeProvider
        {
            public override long GetTimestamp()
            {
                long timestamp = base.GetTimestamp();
                Interlocked.Exchange(ref m_afterNextTimestamp, null)?.Invoke();
                return timestamp;
            }

            public void AfterNextTimestamp(Action callback)
            {
                m_afterNextTimestamp = callback ?? throw new ArgumentNullException(nameof(callback));
            }

            private Action? m_afterNextTimestamp;
        }

        /// <summary>
        /// A session manager over a mocked server whose clock, diagnostics and close path
        /// are observable.
        /// </summary>
        private sealed class Harness : IDisposable
        {
            public Harness(
                bool recordOrder = false,
                int maxSessionCount = 10,
                bool auditing = false,
                MessageSecurityMode securityMode = MessageSecurityMode.None,
                Func<IServerInternal, ApplicationConfiguration, TimeProvider, SessionManager>? createManager = null)
            {
                ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                Server.Setup(s => s.Telemetry).Returns(telemetry);
                Server.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
                Server.Setup(s => s.MessageContext).Returns(ServiceMessageContext.CreateEmpty(telemetry));
                Server.Setup(s => s.IdentityRegistry)
                    .Returns(new ServerIdentityRegistry(Authenticator));
                if (auditing)
                {
                    Server.Setup(s => s.Auditing).Returns(true);
                    Server.Setup(s => s.DefaultAuditContext).Returns(() => Server.Object.DefaultSystemContext);
                    Server.Setup(s => s.ReportAuditEvent(It.IsAny<ISystemContext>(), It.IsAny<AuditEventState>()))
                        .Callback<ISystemContext, AuditEventState>((_, e) =>
                        {
                            lock (Audits)
                            {
                                Audits.Add(e.SourceName?.Value ?? string.Empty);
                            }
                        });
                }
                Server.Setup(s => s.UpdateServerDiagnostics(It.IsAny<Action<ServerDiagnosticsSummaryDataType>>()))
                    .Callback<Action<ServerDiagnosticsSummaryDataType>>(update =>
                    {
                        lock (Diagnostics)
                        {
                            update(Diagnostics);
                        }
                    });
                var diagnostics = new Mock<IServerDiagnostics>();
                int nextSessionId = 0;
                diagnostics.Setup(d => d.CreateSessionDiagnosticsAsync(
                        It.IsAny<ServerSystemContext>(),
                        It.IsAny<SessionDiagnosticsDataType>(),
                        It.IsAny<DiagnosticsUpdateHandler>(),
                        It.IsAny<SessionSecurityDiagnosticsDataType>(),
                        It.IsAny<DiagnosticsUpdateHandler>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<NodeId>(
                        new NodeId((uint)Interlocked.Increment(ref nextSessionId), 1)));
                diagnostics.Setup(d => d.DeleteSessionDiagnosticsAsync(
                        It.IsAny<ServerSystemContext>(),
                        It.IsAny<NodeId>(),
                        It.IsAny<CancellationToken>()))
                    .Callback<ServerSystemContext, NodeId, CancellationToken>((_, _, ct) => DeleteTokens.Add(ct))
                    .Returns(default(ValueTask));
                var capabilities = new Mock<IServerCapabilitiesRegistry>();
                var serverNodeManager = new Mock<IServerNodeManager>();
                serverNodeManager.Setup(m => m.Diagnostics).Returns(diagnostics.Object);
                serverNodeManager.Setup(m => m.Capabilities).Returns(capabilities.Object);
                Server.Setup(s => s.ServerNodeManager).Returns(serverNodeManager.Object);
                Server.Setup(s => s.Diagnostics).Returns(diagnostics.Object);
                Server.Setup(s => s.Capabilities).Returns(capabilities.Object);
                Server.Setup(s => s.DefaultSystemContext).Returns(new ServerSystemContext(Server.Object));

                var configuration = new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration
                    {
                        MinSessionTimeout = 1_000,
                        MaxSessionTimeout = 60_000,
                        MaxSessionCount = maxSessionCount,
                        MaxBrowseContinuationPoints = 10,
                        MaxHistoryContinuationPoints = 10
                    }
                };
                m_certificate = DefaultCertificateFactory.Instance
                    .CreateApplicationCertificate(
                        "urn:opcfoundation:test:session-lifecycle",
                        "SessionLifecycle",
                        "CN=SessionLifecycle",
                        ["localhost"])
                    .SetRSAKeySize(2048)
                    .CreateForRSA();
                Manager = createManager?.Invoke(Server.Object, configuration, Clock) ??
                    (recordOrder
                        ? new OrderRecordingSessionManager(Server.Object, configuration, Clock, Order)
                        : new SessionManager(Server.Object, configuration, Clock));
                Server.Setup(s => s.SessionManager).Returns(Manager);

                // The timeout and termination paths close through the server; route them to
                // the session manager as ServerInternalData does.
                Server.Setup(s => s.CloseSessionAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<NodeId>(),
                        It.IsAny<bool>(),
                        It.IsAny<CancellationToken>()))
                    .Returns<OperationContext, NodeId, bool, CancellationToken>(
                        (_, id, _, ct) => Manager.CloseSessionAsync(id, ct));

                Endpoint = new EndpointDescription
                {
                    EndpointUrl = "opc.tcp://localhost/lifecycle",
                    SecurityPolicyUri = securityMode == MessageSecurityMode.None
                        ? SecurityPolicies.None
                        : SecurityPolicies.Basic256Sha256,
                    SecurityMode = securityMode,
                    UserIdentityTokens =
                    [
                        new UserTokenPolicy
                        {
                            PolicyId = "anonymous",
                            TokenType = UserTokenType.Anonymous,
                            SecurityPolicyUri = SecurityPolicies.None
                        }
                    ]
                };
            }

            public Mock<IServerInternal> Server { get; } = new();

            public HookClock Clock { get; } = new();

            public SessionManager Manager { get; }

            public EndpointDescription Endpoint { get; }

            public ServerDiagnosticsSummaryDataType Diagnostics { get; } = new();

            public List<CancellationToken> DeleteTokens { get; } = [];

            public List<string> Order { get; } = [];

            public List<string> Audits { get; } = [];

            public GatedAnonymousAuthenticator Authenticator { get; } = new();

            public async Task<CreateSessionResult> CreateSessionAsync(
                ByteString clientNonce = default,
                bool certificateErrorAccepted = false)
            {
                OperationContext context = CreateContext(RequestType.CreateSession);
                context.ClientCertificateErrorAccepted = certificateErrorAccepted;
                // The session owns the client certificate once created; a rejected
                // CreateSession leaves it with the caller.
                Certificate clientCertificate = m_certificate.AddRef();
                CreateSessionResult created;
                try
                {
                    created = await Manager.CreateSessionAsync(
                        context,
                        m_certificate,
                        "lifecycle-regression",
                        clientNonce.IsEmpty ? ByteString.From(new byte[32]) : clientNonce,
                        new ApplicationDescription
                        {
                            ApplicationUri = "urn:opcfoundation:test:session-lifecycle"
                        },
                        Endpoint.EndpointUrl,
                        clientCertificate,
                        [],
                        1_000,
                        64 * 1024,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    clientCertificate.Dispose();
                    throw;
                }
                // SessionManager leaves CurrentSessionCount to its caller.
                Diagnostics.CurrentSessionCount++;
                return created;
            }

            public async Task<CreateSessionResult> CreateActivatedSessionAsync()
            {
                CreateSessionResult created = await CreateSessionAsync().ConfigureAwait(false);
                await ActivateAsync(created.AuthenticationToken).ConfigureAwait(false);
                return created;
            }

            public async Task ActivateAsync(NodeId authenticationToken)
            {
                await Manager.ActivateSessionAsync(
                    CreateContext(RequestType.ActivateSession),
                    authenticationToken,
                    new SignatureData(),
                    default,
                    new SignatureData(),
                    [],
                    CancellationToken.None).ConfigureAwait(false);
            }

            public async Task<OperationContext> ValidateAsync(
                NodeId authenticationToken,
                RequestType requestType,
                uint returnDiagnostics = 0)
            {
                return await Manager.ValidateRequestAsync(
                    new RequestHeader { AuthenticationToken = authenticationToken, ReturnDiagnostics = returnDiagnostics },
                    new SecureChannelContext(kChannelId, Endpoint, RequestEncoding.Binary),
                    requestType,
                    RequestLifetime.None).ConfigureAwait(false);
            }

            public void AddSession(NodeId authenticationToken, ISession session)
            {
                var sessions = (ConcurrentDictionary<NodeId, ISession>)typeof(SessionManager)
                    .GetField("m_sessions", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(Manager)!;
                Assert.That(sessions.TryAdd(authenticationToken, session), Is.True);
            }

            public void Dispose()
            {
                Manager.Dispose();
                m_certificate.Dispose();
            }

            private OperationContext CreateContext(RequestType requestType)
            {
                return new OperationContext(
                    new RequestHeader(),
                    new SecureChannelContext(kChannelId, Endpoint, RequestEncoding.Binary),
                    requestType,
                    RequestLifetime.None);
            }

            private readonly Certificate m_certificate;
        }

        /// <summary>
        /// Requests a SessionId, and optionally a session timeout, for every new session.
        /// </summary>
        private sealed class ConfiguringSessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            TimeProvider clock,
            NodeId requestedId,
            double? sessionTimeout = null,
            NodeId? authenticationToken = null)
            : SessionManager(server, configuration, clock)
        {
            protected override SessionCreationParameters ConfigureNewSession(SessionCreationParameters parameters)
            {
                return parameters with
                {
                    RequestedId = requestedId,
                    SessionTimeout = sessionTimeout ?? parameters.SessionTimeout,
                    AuthenticationToken = authenticationToken ?? parameters.AuthenticationToken
                };
            }
        }

        private sealed class WrappingSessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            TimeProvider clock,
            bool leadsToBuiltIn)
            : SessionManager(server, configuration, clock)
        {
            protected override ISessionContinuationPoints WrapContinuationPoints(
                ISession session,
                ISessionContinuationPoints continuationPoints)
            {
                return leadsToBuiltIn
                    ? new ForwardingContinuationPoints(continuationPoints)
                    : new Mock<ISessionContinuationPoints>().Object;
            }
        }

        private sealed class ForwardingContinuationPoints(ISessionContinuationPoints inner)
            : IDelegatingSessionContinuationPoints
        {
            public ISessionContinuationPoints InnerContinuationPoints => inner;

            public int MaxBrowse => inner.MaxBrowse;


            public void SaveBrowse(ContinuationPoint continuationPoint)
            {
                inner.SaveBrowse(continuationPoint);
            }

            public ContinuationPoint? RestoreBrowse(ByteString continuationPoint)
            {
                return inner.RestoreBrowse(continuationPoint);
            }

            public void SaveHistory(OperationContext context, IHistoryContinuationPoint continuationPoint)
            {
                inner.SaveHistory(context, continuationPoint);
            }

            public ValueTask SaveHistoryAsync(
                OperationContext context,
                IHistoryContinuationPoint continuationPoint,
                CancellationToken cancellationToken = default)
            {
                return inner.SaveHistoryAsync(context, continuationPoint, cancellationToken);
            }

            public IHistoryContinuationPoint? RestoreHistory(OperationContext context, ByteString continuationPoint)
            {
                return inner.RestoreHistory(context, continuationPoint);
            }

            public bool ReleaseHistory(ByteString continuationPoint)
            {
                return inner.ReleaseHistory(continuationPoint);
            }

            public ValueTask<IHistoryContinuationPoint?> RestoreHistoryAsync(
                OperationContext context,
                ByteString continuationPoint,
                CancellationToken cancellationToken = default)
            {
                return inner.RestoreHistoryAsync(context, continuationPoint, cancellationToken);
            }
        }

        private sealed class OrderRecordingSessionManager : SessionManager
        {
            public OrderRecordingSessionManager(
                IServerInternal server,
                ApplicationConfiguration configuration,
                TimeProvider clock,
                List<string> order)
                : base(server, configuration, clock)
            {
                m_order = order;
            }

            protected override void ReevaluateIdentityIfStale(
                ISession session,
                SecureChannelContext secureChannelContext)
            {
                m_order.Add("reevaluate");
                base.ReevaluateIdentityIfStale(session, secureChannelContext);
                Opc.Ua.Server.Session.Resolve(session)!.RefreshEffectiveIdentity(
                    new RoleBasedIdentity(session.EffectiveIdentity, [Role.SecurityAdmin], new NamespaceTable()));
            }

            private readonly List<string> m_order;
        }
    }
}
