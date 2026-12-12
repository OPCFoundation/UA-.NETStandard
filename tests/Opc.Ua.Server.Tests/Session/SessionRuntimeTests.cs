// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Identity;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The runtime state a custom <see cref="ISession"/> gets from <see cref="SessionRuntime"/>
    /// and a custom <see cref="ISessionContinuationPoints"/> gets from <see cref="HistoryContinuationStore"/>.
    /// </summary>
    [TestFixture]
    [Category("Session")]
    [Parallelizable]
    public sealed class SessionRuntimeTests
    {
        [Test]
        public void ForeignSessionResolvesToOneAdapter()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));

            ISessionRuntime first = SessionRuntime.Of(session.Object);

            Assert.Multiple(() =>
            {
                Assert.That(first, Is.InstanceOf<ForeignSessionRuntime>());
                Assert.That(SessionRuntime.Of(session.Object), Is.SameAs(first));
            });
        }

        [Test]
        public void ForeignEpochIsStableWhileIdentityIsUnchanged()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);

            NotificationAuthorization? first = runtime.NotificationAuthorization;

            Assert.Multiple(() =>
            {
                Assert.That(first, Is.Not.Null);
                Assert.That(runtime.NotificationAuthorization, Is.SameAs(first));
                Assert.That(runtime.IsNotificationAuthorizationCurrent(first), Is.True);
                Assert.That(NotificationAuthorization.IsCurrent(session.Object, first), Is.True);
            });
        }

        [Test]
        public void ForeignEpochIsKeptForEquivalentGrants()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            NotificationAuthorization? first = runtime.NotificationAuthorization;

            // a new identity object with the same grants, e.g. after a re-activation.
            IUserIdentity replacement = CreateIdentity(ObjectIds.WellKnownRole_Anonymous);
            session.SetupGet(s => s.EffectiveIdentity).Returns(replacement);
            session.Setup(s => s.CaptureIdentityRefreshSnapshot()).Returns(new IdentityRefreshSnapshot(replacement, 2));

            Assert.That(runtime.NotificationAuthorization, Is.SameAs(first));
        }

        [Test]
        public void ForeignEpochChangesWhenGrantsAreRevoked()
        {
            Mock<ISession> session = CreateSession(
                CreateIdentity(ObjectIds.WellKnownRole_Anonymous, ObjectIds.WellKnownRole_Operator));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            NotificationAuthorization? first = runtime.NotificationAuthorization;

            IUserIdentity reduced = CreateIdentity(ObjectIds.WellKnownRole_Anonymous);
            session.SetupGet(s => s.EffectiveIdentity).Returns(reduced);
            session.Setup(s => s.CaptureIdentityRefreshSnapshot()).Returns(new IdentityRefreshSnapshot(reduced, 2));

            NotificationAuthorization? second = runtime.NotificationAuthorization;
            Assert.Multiple(() =>
            {
                Assert.That(second, Is.Not.SameAs(first));
                Assert.That(runtime.IsNotificationAuthorizationCurrent(first), Is.False);
                Assert.That(NotificationAuthorization.IsCurrent(session.Object, first), Is.False);
                Assert.That(NotificationAuthorization.IsCurrent(session.Object, second), Is.True);
            });
        }

        [Test]
        public void StaleForeignIdentityIsNotCurrent()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            NotificationAuthorization? captured = NotificationAuthorization.Capture(session.Object);
            session.SetupGet(s => s.IsIdentityStale).Returns(true);

            Assert.That(NotificationAuthorization.IsCurrent(session.Object, captured), Is.False);
        }

        [Test]
        public void ForeignCredentialsExpireWithTheIdentity()
        {
            Mock<ISession> expired = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            expired.SetupGet(s => s.Identity).Returns(new ExpiringIdentity(DateTime.UtcNow.AddMinutes(-1)));
            Mock<ISession> valid = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            valid.SetupGet(s => s.Identity).Returns(new ExpiringIdentity(DateTime.UtcNow.AddHours(1)));
            Mock<ISession> unlimited = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));

            Assert.Multiple(() =>
            {
                Assert.That(SessionRuntime.Of(expired.Object).HaveCredentialsExpired(), Is.True);
                Assert.That(SessionRuntime.Of(valid.Object).HaveCredentialsExpired(), Is.False);
                Assert.That(SessionRuntime.Of(unlimited.Object).HaveCredentialsExpired(), Is.False);
            });
        }

        [Test]
        public void ForeignRejectedRequestsAreCountedInSessionDiagnostics()
        {
            var diagnostics = new SessionDiagnosticsDataType
            {
                TotalRequestCount = new ServiceCounterDataType(),
                ReadCount = new ServiceCounterDataType()
            };
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            session.Setup(s => s.UpdateDiagnostics(It.IsAny<Action<SessionDiagnosticsDataType>>()))
                .Callback<Action<SessionDiagnosticsDataType>>(update => update(diagnostics));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);

            runtime.UpdateRejectedRequestCounters(RequestType.Read, StatusCodes.BadUserAccessDenied);
            runtime.UpdateRejectedRequestCounters(RequestType.Read, StatusCodes.BadTooManyOperations);

            Assert.Multiple(() =>
            {
                Assert.That(diagnostics.ReadCount.ErrorCount, Is.EqualTo(2));
                Assert.That(diagnostics.TotalRequestCount.ErrorCount, Is.EqualTo(2));
                Assert.That(diagnostics.UnauthorizedRequestCount, Is.EqualTo(1));
            });
        }

        [Test]
        public void ForeignCloseIsClaimedOnce()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));

            Assert.Multiple(() =>
            {
                Assert.That(SessionTermination.IsClosingOrClaimed(session.Object), Is.False);
                Assert.That(SessionTermination.TryClaimClose(session.Object), Is.True);
                Assert.That(SessionTermination.TryClaimClose(session.Object), Is.False);
                Assert.That(SessionTermination.IsClosingOrClaimed(session.Object), Is.True);
            });
        }

        [Test]
        public void ForeignSessionThatIsClosingCannotBeClaimed()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            session.SetupGet(s => s.IsClosing).Returns(true);

            Assert.That(SessionTermination.TryClaimClose(session.Object), Is.False);
        }

        [Test]
        public void ForeignActivationMarksIdentityStaleWhenRolesChanged()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            session.Setup(s => s.Activate(
                    It.IsAny<OperationContext>(), It.IsAny<IUserIdentityTokenHandler>(), It.IsAny<IUserIdentity>(),
                    It.IsAny<IUserIdentity>(), It.IsAny<ArrayOf<string>>(), It.IsAny<Nonce>()))
                .Returns(true);
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            IUserIdentity identity = session.Object.Identity;

            bool unchanged = runtime.Activate(
                null!, session.Object.IdentityToken, identity, identity, default, null!, expectedIdentityGeneration: 1);
            session.Verify(s => s.MarkIdentityStale(), Times.Never);
            bool changed = runtime.Activate(
                null!, session.Object.IdentityToken, identity, identity, default, null!, expectedIdentityGeneration: 0);

            Assert.Multiple(() =>
            {
                Assert.That(unchanged, Is.True);
                Assert.That(changed, Is.True);
            });
            session.Verify(s => s.MarkIdentityStale(), Times.Once);
        }

        [Test]
        public void ForeignSessionHasNoTrackedEphemeralKey()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            var key = new EphemeralKeyType();
            session.Setup(s => s.GetNewEphemeralKey()).Returns(key);
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);

            Assert.Multiple(() =>
            {
                Assert.That(runtime.TakeUnsentEphemeralKey(), Is.Null);
                Assert.That(runtime.TakeReplacementEphemeralKey(), Is.SameAs(key));
                Assert.That(runtime.CanCreateEphemeralKey(SecurityPolicies.ECC_nistP256), Is.True);
                Assert.That(runtime.ServerNonceData.IsEmpty, Is.True);
            });
        }

        [Test]
        public void ForeignSessionRegistrationIsAnsweredByTheSessionList()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));

            bool answered = SessionRuntime.Of(session.Object).TryGetRegistration(null!, out bool registered);

            Assert.Multiple(() =>
            {
                Assert.That(answered, Is.False);
                Assert.That(registered, Is.False);
            });
        }

        [Test]
        public async Task ForeignContinuationStoreUsesTheContextFreeMembersAsync()
        {
            var points = new Mock<ISessionContinuationPoints>();
            var point = new Mock<IHistoryContinuationPoint>();
            ByteString token = ByteString.From([1, 2, 3]);
#pragma warning disable CS0618 // the members a custom store implements.
            points.Setup(p => p.RestoreHistory(token)).Returns(point.Object);
            points.Setup(p => p.SaveHistoryAsync(point.Object, It.IsAny<CancellationToken>())).Returns(default(ValueTask));
#pragma warning restore CS0618
            IHistoryContinuationStore store = HistoryContinuationStore.Of(points.Object);

            store.SaveHistory(point.Object, default);
            await store.SaveHistoryAsync(point.Object, default, CancellationToken.None).ConfigureAwait(false);
            IHistoryContinuationPoint? restored = store.RestoreHistory(token, default);
            store.MaxHistoryValues = 5;

            Assert.Multiple(() =>
            {
                Assert.That(store.RequestBound, Is.Null);
                Assert.That(HistoryContinuationStore.Of(points.Object), Is.SameAs(store));
                Assert.That(restored, Is.SameAs(point.Object));
            });
#pragma warning disable CS0618
            points.Verify(p => p.SaveHistory(point.Object), Times.Once);
            points.Verify(p => p.SaveHistoryAsync(point.Object, It.IsAny<CancellationToken>()), Times.Once);
#pragma warning restore CS0618
        }

        [Test]
        public void SessionWithoutRuntimeStoreHasNoRequestBoundStore()
        {
            var points = new Mock<ISessionContinuationPoints>();
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            session.SetupGet(s => s.ContinuationPoints).Returns(points.Object);

            Assert.Multiple(() =>
            {
                Assert.That(HistoryContinuationStore.RequestBoundOf(session.Object), Is.Null);
                Assert.That(HistoryContinuationStore.RequestBoundOf(null), Is.Null);
            });
        }

        private static Mock<ISession> CreateSession(IUserIdentity effectiveIdentity)
        {
            var identity = new UserIdentity();
            var session = new Mock<ISession>();
            session.SetupGet(s => s.IdentityToken).Returns(new AnonymousIdentityTokenHandler());
            session.SetupGet(s => s.Identity).Returns(identity);
            session.SetupGet(s => s.EffectiveIdentity).Returns(effectiveIdentity);
            session.SetupGet(s => s.ClientApplicationUri).Returns("urn:test:client");
            session.Setup(s => s.CaptureIdentityRefreshSnapshot())
                .Returns(new IdentityRefreshSnapshot(effectiveIdentity, 1));
            return session;
        }

        private static IUserIdentity CreateIdentity(params NodeId[] roles)
        {
            var identity = new Mock<IUserIdentity>();
            identity.SetupGet(i => i.TokenType).Returns(UserTokenType.Anonymous);
            identity.SetupGet(i => i.GrantedRoleIds).Returns(roles.ToArrayOf());
            return identity.Object;
        }

        private sealed class ExpiringIdentity : UserIdentity, IIdentityExpiration
        {
            public ExpiringIdentity(DateTime expiresAt)
            {
                ExpiresAt = expiresAt;
            }

            public DateTime? ExpiresAt { get; }
        }
    }
}
