// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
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
        public void ForeignEpochChangesWhenGrantsChangeInPlace()
        {
            var effective = new Mock<IUserIdentity>();
            effective.SetupGet(i => i.TokenType).Returns(UserTokenType.Anonymous);
            effective.SetupGet(i => i.GrantedRoleIds)
                .Returns(new[] { ObjectIds.WellKnownRole_Anonymous, ObjectIds.WellKnownRole_Operator }.ToArrayOf());
            Mock<ISession> session = CreateSession(effective.Object);
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            NotificationAuthorization? first = runtime.NotificationAuthorization;

            // the same identity object loses a role, with no new generation.
            effective.SetupGet(i => i.GrantedRoleIds)
                .Returns(new[] { ObjectIds.WellKnownRole_Anonymous }.ToArrayOf());

            Assert.Multiple(() =>
            {
                Assert.That(runtime.IsNotificationAuthorizationCurrent(first), Is.False);
                Assert.That(NotificationAuthorization.IsCurrent(session.Object, first), Is.False);
            });
        }

        [Test]
        public void ForeignEpochChangesWhenGrantsAreAdded()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            NotificationAuthorization? first = runtime.NotificationAuthorization;

            IUserIdentity extended = CreateIdentity(ObjectIds.WellKnownRole_Anonymous, ObjectIds.WellKnownRole_Operator);
            session.SetupGet(s => s.EffectiveIdentity).Returns(extended);
            session.Setup(s => s.CaptureIdentityRefreshSnapshot()).Returns(new IdentityRefreshSnapshot(extended, 2));
            NotificationAuthorization? second = runtime.NotificationAuthorization;

            // revoking the added role again must not bring back an epoch admitted under it.
            IUserIdentity reduced = CreateIdentity(ObjectIds.WellKnownRole_Anonymous);
            session.SetupGet(s => s.EffectiveIdentity).Returns(reduced);
            session.Setup(s => s.CaptureIdentityRefreshSnapshot()).Returns(new IdentityRefreshSnapshot(reduced, 3));
            NotificationAuthorization? third = runtime.NotificationAuthorization;

            Assert.Multiple(() =>
            {
                Assert.That(second, Is.Not.SameAs(first));
                Assert.That(third, Is.Not.SameAs(second));
                Assert.That(runtime.IsNotificationAuthorizationCurrent(second), Is.False);
            });
        }

        [Test]
        public void ForeignAnonymousEpochWithoutApplicationUriIsKeptOnReactivation()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            session.SetupGet(s => s.ClientApplicationUri).Returns((string?)null);
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            NotificationAuthorization? first = runtime.NotificationAuthorization;

            IUserIdentity replacement = CreateIdentity(ObjectIds.WellKnownRole_Anonymous);
            session.SetupGet(s => s.EffectiveIdentity).Returns(replacement);
            session.Setup(s => s.CaptureIdentityRefreshSnapshot()).Returns(new IdentityRefreshSnapshot(replacement, 2));

            Assert.That(runtime.NotificationAuthorization, Is.SameAs(first));
        }

        [Test]
        public void ForeignAnonymousEpochChangesWithApplicationUri()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            NotificationAuthorization? first = runtime.NotificationAuthorization;

            session.SetupGet(s => s.ClientApplicationUri).Returns("urn:test:other");

            Assert.That(runtime.NotificationAuthorization, Is.Not.SameAs(first));
        }

        [Test]
        public void ForeignEpochIsRetiredByInvalidationEvenWithSameGrants()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            NotificationAuthorization? first = runtime.NotificationAuthorization;

            runtime.InvalidateIdentity();
            // refreshed with the same grants before the next notification check.
            IUserIdentity refreshed = CreateIdentity(ObjectIds.WellKnownRole_Anonymous);
            session.SetupGet(s => s.EffectiveIdentity).Returns(refreshed);
            session.Setup(s => s.CaptureIdentityRefreshSnapshot()).Returns(new IdentityRefreshSnapshot(refreshed, 2));

            Assert.Multiple(() =>
            {
                Assert.That(runtime.NotificationAuthorization, Is.Not.SameAs(first));
                Assert.That(runtime.IsNotificationAuthorizationCurrent(first), Is.False);
            });
            session.Verify(s => s.MarkIdentityStale(), Times.Once);
        }

        [Test]
        public void ForeignCredentialsExpireWithTheIdentity()
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            Mock<ISession> expiring = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            expiring.SetupGet(s => s.Identity).Returns(new ExpiringIdentity(clock.GetUtcNow().UtcDateTime.AddMinutes(1)));
            Mock<ISession> unlimited = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            ISessionRuntime runtime = SessionRuntime.Of(expiring.Object);

            bool beforeExpiry = runtime.HaveCredentialsExpired(clock);
            clock.Advance(TimeSpan.FromMinutes(2));

            Assert.Multiple(() =>
            {
                Assert.That(beforeExpiry, Is.False);
                Assert.That(runtime.HaveCredentialsExpired(clock), Is.True);
                Assert.That(SessionRuntime.Of(unlimited.Object).HaveCredentialsExpired(clock), Is.False);
            });
        }

        [Test]
        public void ForeignExpiredCredentialsAreRejectedAtAdmission()
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var diagnostics = new SessionDiagnosticsDataType
            {
                TotalRequestCount = new ServiceCounterDataType(),
                ReadCount = new ServiceCounterDataType()
            };
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            session.SetupGet(s => s.Identity).Returns(new ExpiringIdentity(clock.GetUtcNow().UtcDateTime.AddMinutes(-1)));
            session.Setup(s => s.UpdateDiagnostics(It.IsAny<Action<SessionDiagnosticsDataType>>()))
                .Callback<Action<SessionDiagnosticsDataType>>(update => update(diagnostics));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);

            ServiceResultException? error = Assert.Throws<ServiceResultException>(
                () => runtime.ValidateCredentials(RequestType.Read, clock));

            Assert.Multiple(() =>
            {
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenInvalid));
                Assert.That(diagnostics.ReadCount.ErrorCount, Is.EqualTo(1));
                Assert.That(() => runtime.ValidateCredentials(RequestType.CloseSession, clock), Throws.Nothing);
                // the requests that renew the credentials are admitted with the expired ones.
                Assert.That(() => runtime.ValidateCredentials(RequestType.ActivateSession, clock), Throws.Nothing);
                Assert.That(() => runtime.ValidateCredentials(RequestType.CreateSession, clock), Throws.Nothing);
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
        public void ForeignActivationsThatRestoreGrantsDoNotRestoreTheEpoch()
        {
            IUserIdentity original = CreateIdentity(ObjectIds.WellKnownRole_Anonymous);
            Mock<ISession> session = CreateSession(original);
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            NotificationAuthorization? first = runtime.NotificationAuthorization;
            session.Setup(s => s.Activate(
                    It.IsAny<OperationContext>(), It.IsAny<IUserIdentityTokenHandler>(), It.IsAny<IUserIdentity>(),
                    It.IsAny<IUserIdentity>(), It.IsAny<ArrayOf<string>>(), It.IsAny<Nonce>()))
                .Callback<OperationContext, IUserIdentityTokenHandler, IUserIdentity, IUserIdentity, ArrayOf<string>, Nonce>(
                    (_, _, _, effective, _, _) => session.SetupGet(s => s.EffectiveIdentity).Returns(effective))
                .Returns(true);
            IUserIdentityTokenHandler token = session.Object.IdentityToken;
            IUserIdentity identity = session.Object.Identity;

            // two activations with no notification check in between: grants added, then restored.
            runtime.Activate(null!, token, identity,
                CreateIdentity(ObjectIds.WellKnownRole_Anonymous, ObjectIds.WellKnownRole_Operator),
                default, null!, expectedIdentityGeneration: 1);
            runtime.Activate(null!, token, identity, original, default, null!, expectedIdentityGeneration: 1);

            Assert.Multiple(() =>
            {
                Assert.That(runtime.NotificationAuthorization, Is.Not.SameAs(first));
                Assert.That(runtime.IsNotificationAuthorizationCurrent(first), Is.False);
            });
        }

        [Test]
        public void ForeignActivationInvalidatesAgainAfterConcurrentRoleChange()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            // a role change arrives while the custom Activate commits.
            session.Setup(s => s.Activate(
                    It.IsAny<OperationContext>(), It.IsAny<IUserIdentityTokenHandler>(), It.IsAny<IUserIdentity>(),
                    It.IsAny<IUserIdentity>(), It.IsAny<ArrayOf<string>>(), It.IsAny<Nonce>()))
                .Callback(runtime.InvalidateIdentity)
                .Returns(true);
            IUserIdentity identity = session.Object.Identity;

            runtime.Activate(
                null!, session.Object.IdentityToken, identity, identity, default, null!, expectedIdentityGeneration: 1);

            // once by the role change, once more after the commit that may have cleared it.
            session.Verify(s => s.MarkIdentityStale(), Times.Exactly(2));
        }

        [Test]
        public void ForeignActivationSucceedsWhenSamplingAfterCommitFails()
        {
            IUserIdentity original = CreateIdentity(ObjectIds.WellKnownRole_Anonymous);
            Mock<ISession> session = CreateSession(original);
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            NotificationAuthorization? first = runtime.NotificationAuthorization;
            session.Setup(s => s.Activate(
                    It.IsAny<OperationContext>(), It.IsAny<IUserIdentityTokenHandler>(), It.IsAny<IUserIdentity>(),
                    It.IsAny<IUserIdentity>(), It.IsAny<ArrayOf<string>>(), It.IsAny<Nonce>()))
                .Callback(() => session.SetupGet(s => s.EffectiveIdentity).Throws<InvalidOperationException>())
                .Returns(true);
            IUserIdentity identity = session.Object.Identity;

            bool changed = runtime.Activate(
                null!, session.Object.IdentityToken, identity, original, default, null!, expectedIdentityGeneration: 1);
            session.SetupGet(s => s.EffectiveIdentity).Returns(original);

            Assert.Multiple(() =>
            {
                Assert.That(changed, Is.True);
                // the epoch from before the activation is retired.
                Assert.That(runtime.IsNotificationAuthorizationCurrent(first), Is.False);
            });
        }

        [Test]
        public void ForeignActivationSucceedsWhenStaleMarkFails()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            session.Setup(s => s.Activate(
                    It.IsAny<OperationContext>(), It.IsAny<IUserIdentityTokenHandler>(), It.IsAny<IUserIdentity>(),
                    It.IsAny<IUserIdentity>(), It.IsAny<ArrayOf<string>>(), It.IsAny<Nonce>()))
                .Returns(true);
            session.Setup(s => s.MarkIdentityStale()).Throws<InvalidOperationException>();
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            IUserIdentity identity = session.Object.Identity;

            // the roles changed since the activation started, and marking the identity stale fails.
            bool changed = runtime.Activate(
                null!, session.Object.IdentityToken, identity, identity, default, null!, expectedIdentityGeneration: 0);

            Assert.Multiple(() =>
            {
                Assert.That(changed, Is.True);
                Assert.That(runtime.IsNotificationAuthorizationCurrent(runtime.NotificationAuthorization), Is.False);
            });
        }

        [Test]
        public void ForeignSampleDuringInvalidationIsNeverCurrent()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            NotificationAuthorization? during = null;
            // a request samples the epoch while the invalidation runs, before the stale mark.
            session.Setup(s => s.MarkIdentityStale()).Callback(() => during = runtime.NotificationAuthorization);

            runtime.InvalidateIdentity();

            Assert.Multiple(() =>
            {
                Assert.That(during, Is.Not.Null);
                Assert.That(runtime.IsNotificationAuthorizationCurrent(during), Is.False);
            });
        }

        [Test]
        public void ForeignSampleDuringOverlappingInvalidationsIsNeverCurrent()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            int marks = 0;
            NotificationAuthorization? during = null;
            bool currentDuring = true;
            // a second role event arrives before the first marks the identity stale, and a
            // request samples while both are still pending.
            session.Setup(s => s.MarkIdentityStale()).Callback(() =>
            {
                if (++marks == 1)
                {
                    runtime.InvalidateIdentity();
                    return;
                }
                during = runtime.NotificationAuthorization;
                currentDuring = runtime.IsNotificationAuthorizationCurrent(during);
            });

            runtime.InvalidateIdentity();

            Assert.Multiple(() =>
            {
                Assert.That(during, Is.Not.Null);
                Assert.That(currentDuring, Is.False);
                Assert.That(runtime.IsNotificationAuthorizationCurrent(during), Is.False);
            });
        }

        [Test]
        public void ForeignActivationDuringRunningInvalidationInvalidatesAgain()
        {
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            ISessionRuntime runtime = SessionRuntime.Of(session.Object);
            IUserIdentity identity = session.Object.Identity;
            int marks = 0;
            // an activation starts and commits while an invalidation has begun but not yet
            // marked the identity stale; the commit may clear what the invalidation would mark.
            session.Setup(s => s.MarkIdentityStale()).Callback(() =>
            {
                if (++marks == 1)
                {
                    runtime.Activate(
                        null!, session.Object.IdentityToken, identity, identity, default, null!,
                        expectedIdentityGeneration: 1);
                }
            });
            session.Setup(s => s.Activate(
                    It.IsAny<OperationContext>(), It.IsAny<IUserIdentityTokenHandler>(), It.IsAny<IUserIdentity>(),
                    It.IsAny<IUserIdentity>(), It.IsAny<ArrayOf<string>>(), It.IsAny<Nonce>()))
                .Returns(true);

            runtime.InvalidateIdentity();

            // once by the invalidation, once more by the activation that overlapped it.
            session.Verify(s => s.MarkIdentityStale(), Times.Exactly(2));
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
        public async Task ForeignContinuationStorePassesTheOperationContextAsync()
        {
            var points = new Mock<ISessionContinuationPoints>();
            var point = new Mock<IHistoryContinuationPoint>();
            ByteString token = ByteString.From([1, 2, 3]);
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.HistoryRead, RequestLifetime.None);
            points.Setup(p => p.RestoreHistory(context, token)).Returns(point.Object);
            points.Setup(p => p.RestoreHistoryAsync(context, token, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IHistoryContinuationPoint?>(point.Object));
            points.Setup(p => p.SaveHistoryAsync(context, point.Object, It.IsAny<CancellationToken>()))
                .Returns(default(ValueTask));
            IHistoryContinuationStore store = HistoryContinuationStore.Of(points.Object);

            store.SaveHistory(point.Object, context);
            await store.SaveHistoryAsync(point.Object, context, CancellationToken.None).ConfigureAwait(false);
            IHistoryContinuationPoint? restored = store.RestoreHistory(token, context);
            IHistoryContinuationPoint? restoredAsync = await store.RestoreHistoryAsync(
                token, context, CancellationToken.None).ConfigureAwait(false);
            store.MaxHistoryValues = 5;

            Assert.Multiple(() =>
            {
                Assert.That(store.RequestBound, Is.Null);
                Assert.That(HistoryContinuationStore.Of(points.Object), Is.SameAs(store));
                Assert.That(restored, Is.SameAs(point.Object));
                Assert.That(restoredAsync, Is.SameAs(point.Object));
            });
            points.Verify(p => p.SaveHistory(context, point.Object), Times.Once);
            points.Verify(p => p.SaveHistoryAsync(context, point.Object, It.IsAny<CancellationToken>()), Times.Once);
            points.Verify(p => p.RestoreHistory(context, token), Times.Once);
            points.Verify(p => p.RestoreHistoryAsync(context, token, It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Wrappers retain the built-in store's request scopes and configured value budget.
        /// </summary>
        [Test]
        public void WrappedContinuationStoreUsesInnerRequestScopesAndValueBudget()
        {
            var points = new SessionContinuationPoints(() => new NodeId(99, 1), 10, 10, null);
            var inner = new Mock<IDelegatingSessionContinuationPoints>();
            inner.SetupGet(p => p.InnerContinuationPoints).Returns(points);
            var outer = new Mock<IDelegatingSessionContinuationPoints>();
            outer.SetupGet(p => p.InnerContinuationPoints).Returns(inner.Object);
            Mock<ISession> session = CreateSession(CreateIdentity(ObjectIds.WellKnownRole_Anonymous));
            session.SetupGet(s => s.ContinuationPoints).Returns(outer.Object);
            IHistoryContinuationStore store = HistoryContinuationStore.Of(outer.Object);

            store.MaxHistoryValues = 5;

            Assert.Multiple(() =>
            {
                Assert.That(store.RequestBound, Is.SameAs(points));
                Assert.That(HistoryContinuationStore.RequestBoundOf(session.Object), Is.SameAs(points));
                Assert.That(points.MaxHistoryValues, Is.EqualTo(5));
            });
        }

        [Test]
        public async Task ForeignContinuationStoreWithoutContextDisposesSavedPointsAsync()
        {
            var points = new Mock<ISessionContinuationPoints>(MockBehavior.Strict);
            var point = new Mock<IHistoryContinuationPoint>();
            IHistoryContinuationStore store = HistoryContinuationStore.Of(points.Object);
            ByteString token = ByteString.From([1, 2, 3]);

            Assert.Throws<ArgumentNullException>(() => store.SaveHistory(point.Object, null));
            await Assert.ThrowsAsync<ArgumentNullException>(
                async () => await store.SaveHistoryAsync(point.Object, null, CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(store.RestoreHistory(token, null), Is.Null);
            Assert.That(await store.RestoreHistoryAsync(token, null, CancellationToken.None).ConfigureAwait(false), Is.Null);
            point.Verify(p => p.Dispose(), Times.Exactly(2));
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
