// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Contains tests for the shares that sources of projected events have in the event identities.
    /// </summary>
    [TestFixture]
    public sealed class EventIdentityShareTests
    {
        /// <summary>
        /// Verifies that a source that exceeds its share drops its own oldest identity only.
        /// </summary>
        [Test]
        public void SourceDropsItsOwnOldestIdentity()
        {
            using var fixture = new ShareFixture(projected: 4);
            using EventManager.EventIdentityShare first = fixture.Manager.CreateEventIdentityShare();
            using EventManager.EventIdentityShare second = fixture.Manager.CreateEventIdentityShare();
            BaseEventState other = fixture.Project(second, 100);
            BaseEventState oldest = fixture.Project(first, 1);
            fixture.Project(first, 2);
            fixture.Project(first, 3);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.Count, Is.EqualTo(2));
                Assert.That(second.Count, Is.EqualTo(1));
                Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, oldest), Throws.Nothing,
                    "An occurrence that is no longer listed can still be delivered.");
                Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, other), Throws.Nothing);
                Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, Event(1)), Throws.Nothing);
            }
            AssertConflict(fixture, 2);
            AssertConflict(fixture, 3);
            AssertConflict(fixture, 100);
        }

        /// <summary>
        /// Verifies that a new source makes the shares of the other sources smaller, so that the
        /// identities of all sources stay within the limit.
        /// </summary>
        [Test]
        public void NewSourceTrimsTheOtherShares()
        {
            using var fixture = new ShareFixture(projected: 6);
            using EventManager.EventIdentityShare first = fixture.Manager.CreateEventIdentityShare();
            for (int id = 1; id <= 6; id++)
            {
                fixture.Project(first, id);
            }
            Assert.That(first.Count, Is.EqualTo(6));

            using (EventManager.EventIdentityShare second = fixture.Manager.CreateEventIdentityShare())
            {
                Assert.That(first.Count, Is.EqualTo(6), "A source without events has no share.");
                fixture.Project(second, 100);
                Assert.That(first.Count, Is.EqualTo(3));
                using EventManager.EventIdentityShare third = fixture.Manager.CreateEventIdentityShare();
                fixture.Project(third, 200);
                Assert.That(first.Count, Is.EqualTo(2));
            }

            fixture.Project(first, 7);
            fixture.Project(first, 8);
            fixture.Project(first, 9);
            Assert.That(first.Count, Is.EqualTo(5), "Removed sources return their share.");
        }

        /// <summary>
        /// Verifies that projected and native events do not use the capacity of each other.
        /// </summary>
        [Test]
        public void ProjectedAndNativeEventsHaveSeparateCapacity()
        {
            using var fixture = new ShareFixture(projected: 2, native: 1);
            using EventManager.EventIdentityShare share = fixture.Manager.CreateEventIdentityShare();
            for (int id = 1; id <= 10; id++)
            {
                fixture.Project(share, id);
            }
            BaseEventState native = Event(100);
            fixture.Manager.AdmitEvent(fixture.Context, native);

            ServiceResultException? full = Assert.Throws<ServiceResultException>(
                () => fixture.Manager.AdmitEvent(fixture.Context, Event(101)));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(full!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
                Assert.That(() => fixture.Project(share, 11), Throws.Nothing);
                Assert.That(share.Count, Is.EqualTo(2));
            }
            GC.KeepAlive(native);
        }

        /// <summary>
        /// Verifies that removing a source releases its identities at once.
        /// </summary>
        [Test]
        public void RemovedSourceReleasesItsIdentities()
        {
            using var fixture = new ShareFixture(projected: 4);
            EventManager.EventIdentityShare share = fixture.Manager.CreateEventIdentityShare();
            BaseEventState projected = fixture.Project(share, 1);
            AssertConflict(fixture, 1);

            share.Dispose();
            share.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(share.Count, Is.Zero);
                Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, Event(1)), Throws.Nothing);
                Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, projected), Throws.Nothing,
                    "An occurrence that is still queued can be delivered.");
                Assert.That(() => fixture.Project(share, 2), Throws.InstanceOf<ObjectDisposedException>());
            }
        }

        /// <summary>
        /// Verifies that a reservation that is given up without an event returns its place.
        /// </summary>
        [Test]
        public void ReservationWithoutEventReturnsItsPlace()
        {
            using var fixture = new ShareFixture(projected: 2);
            using EventManager.EventIdentityShare share = fixture.Manager.CreateEventIdentityShare();
            fixture.Project(share, 1);
            fixture.Manager.ReserveEventIdentity(Id(2), new Origin(), share).Dispose();

            Assert.That(share.Count, Is.EqualTo(1));
            fixture.Project(share, 3);
            AssertConflict(fixture, 1);
            AssertConflict(fixture, 3);
        }

        /// <summary>
        /// Verifies that refreshing an occurrence lists its identity again, unless another source
        /// uses the EventId meanwhile.
        /// </summary>
        /// <param name="reused">Whether another source reported the EventId meanwhile.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void RefreshListsTheIdentityAgain(bool reused)
        {
            using var fixture = new ShareFixture(projected: 1);
            using EventManager.EventIdentityShare share = fixture.Manager.CreateEventIdentityShare();
            using EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(Id(1), new Origin(), share);
            reservation.Attach(fixture.Context, Event(1));
            fixture.Project(share, 2);
            BaseEventState native = Event(1);
            if (reused)
            {
                fixture.Manager.AdmitEvent(fixture.Context, native);
                ServiceResultException? error = Assert.Throws<ServiceResultException>(
                    () => reservation.Attach(fixture.Context, Event(1)));
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            }
            else
            {
                reservation.Attach(fixture.Context, Event(1));
                Assert.That(share.Count, Is.EqualTo(1));
                AssertConflict(fixture, 1);
            }
            GC.KeepAlive(native);
        }

        /// <summary>
        /// Verifies that the identity of an occurrence that two sources report stays listed when
        /// the earlier source is removed.
        /// </summary>
        [Test]
        public void LatestSourceKeepsACommonIdentity()
        {
            using var fixture = new ShareFixture(projected: 4);
            EventManager.EventIdentityShare earlier = fixture.Manager.CreateEventIdentityShare();
            using EventManager.EventIdentityShare latest = fixture.Manager.CreateEventIdentityShare();
            var origin = new Origin();
            fixture.Project(earlier, 1, origin);
            fixture.Project(latest, 1, origin);

            earlier.Dispose();

            Assert.That(latest.Count, Is.EqualTo(1));
            AssertConflict(fixture, 1);
        }

        /// <summary>
        /// Verifies that a source of projected events cannot use the EventId of a refresh event.
        /// </summary>
        [Test]
        public void ProjectedEventCannotUseARefreshEventId()
        {
            using var fixture = new ShareFixture(projected: 4);
            using EventManager.EventIdentityShare share = fixture.Manager.CreateEventIdentityShare();
            ByteString eventId = fixture.Manager.CreateRefreshEventId();

            ServiceResultException? error = Assert.Throws<ServiceResultException>(
                () => fixture.Manager.ReserveEventIdentity(eventId, new Origin(), share));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        /// <summary>
        /// Verifies that a reservation that is given up does not drop an identity of a full share.
        /// </summary>
        [Test]
        public void ReservationWithoutEventKeepsTheOldestIdentity()
        {
            using var fixture = new ShareFixture(projected: 2);
            using EventManager.EventIdentityShare share = fixture.Manager.CreateEventIdentityShare();
            fixture.Project(share, 1);
            fixture.Project(share, 2);

            using (fixture.Manager.ReserveEventIdentity(Id(3), new Origin(), share))
            {
                AssertConflict(fixture, 1);
                AssertConflict(fixture, 3);
            }

            Assert.That(share.Count, Is.EqualTo(2));
            AssertConflict(fixture, 1);
            AssertConflict(fixture, 2);
            Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, Event(3)), Throws.Nothing);
        }

        /// <summary>
        /// Verifies that a source whose first event fails takes nothing from the other sources.
        /// </summary>
        /// <param name="conflict">Whether the EventId is in use, or the event is given up.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void FailedFirstEventDoesNotTrimTheOtherShares(bool conflict)
        {
            using var fixture = new ShareFixture(projected: 4);
            using EventManager.EventIdentityShare first = fixture.Manager.CreateEventIdentityShare();
            for (int id = 1; id <= 4; id++)
            {
                fixture.Project(first, id);
            }

            using EventManager.EventIdentityShare second = fixture.Manager.CreateEventIdentityShare();
            if (conflict)
            {
                Assert.That(() => fixture.Manager.ReserveEventIdentity(Id(1), new Origin(), second),
                    Throws.InstanceOf<ServiceResultException>());
            }
            else
            {
                fixture.Manager.ReserveEventIdentity(Id(5), new Origin(), second).Dispose();
            }

            Assert.That(first.Count, Is.EqualTo(4));
            fixture.Project(first, 6);
            Assert.That(first.Count, Is.EqualTo(4), "The source without an event has no share.");
        }

        /// <summary>
        /// Verifies that sources that outnumber the limit do not exceed it.
        /// </summary>
        [Test]
        public void MoreSourcesThanIdentitiesStayWithinTheLimit()
        {
            using var fixture = new ShareFixture(projected: 2);
            var shares = new List<EventManager.EventIdentityShare>();
            for (int source = 1; source <= 5; source++)
            {
                EventManager.EventIdentityShare share = fixture.Manager.CreateEventIdentityShare();
                shares.Add(share);
                BaseEventState projected = fixture.Project(share, source);

                int listed = 0;
                shares.ForEach(item => listed += item.Count);
                Assert.That(listed, Is.EqualTo(source <= 2 ? source : 0));
                Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, projected), Throws.Nothing);
            }
            Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, Event(5)), Throws.Nothing);
        }

        /// <summary>
        /// Verifies that an occurrence that two sources report stays listed as long as one of them
        /// keeps it, in whichever way the other one gives it up.
        /// </summary>
        /// <param name="removed">The source that gives up the identity.</param>
        /// <param name="evict">Whether further events evict the identity, or the source is removed.</param>
        [TestCase(0, false)]
        [TestCase(0, true)]
        [TestCase(1, false)]
        [TestCase(1, true)]
        public void CommonIdentityStaysUntilNoSourceKeepsIt(int removed, bool evict)
        {
            using var fixture = new ShareFixture(projected: 4);
            EventManager.EventIdentityShare[] shares =
                [fixture.Manager.CreateEventIdentityShare(), fixture.Manager.CreateEventIdentityShare()];
            var origin = new Origin();
            fixture.Project(shares[0], 1, origin);
            fixture.Project(shares[1], 1, origin);
            Assert.That(shares[0].Count + shares[1].Count, Is.EqualTo(2));

            GiveUp(shares[removed], 10);
            AssertConflict(fixture, 1);

            GiveUp(shares[1 - removed], 20);
            Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, Event(1)), Throws.Nothing);

            void GiveUp(EventManager.EventIdentityShare share, int id)
            {
                if (!evict)
                {
                    share.Dispose();
                    return;
                }
                fixture.Project(share, id);
                fixture.Project(share, id + 1);
            }
        }

        /// <summary>
        /// Verifies that an occurrence stays listed while a second source has reserved it, although
        /// the first source is removed before the second one commits its event.
        /// </summary>
        [Test]
        public void ReservedCommonIdentityOutlivesTheFirstSource()
        {
            using var fixture = new ShareFixture(projected: 4);
            EventManager.EventIdentityShare first = fixture.Manager.CreateEventIdentityShare();
            using EventManager.EventIdentityShare second = fixture.Manager.CreateEventIdentityShare();
            var origin = new Origin();
            fixture.Project(first, 1, origin);
            using EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(Id(1), origin, second);

            first.Dispose();
            AssertConflict(fixture, 1);
            BaseEventState projected = Event(1);
            reservation.Attach(fixture.Context, projected);

            Assert.That(second.Count, Is.EqualTo(1));
            AssertConflict(fixture, 1);
            GC.KeepAlive(projected);
        }

        /// <summary>
        /// Verifies that an occurrence that its source listed again stays listed, when another
        /// source had reserved it meanwhile and gives it up.
        /// </summary>
        [Test]
        public void ListedAgainIdentityOutlivesACancelledReservation()
        {
            using var fixture = new ShareFixture(projected: 2);
            using EventManager.EventIdentityShare first = fixture.Manager.CreateEventIdentityShare();
            using EventManager.EventIdentityShare second = fixture.Manager.CreateEventIdentityShare();
            var origin = new Origin();
            using EventManager.EventIdentityReservation reservation = Evict(fixture, first, origin);
            ReserveAndCancel();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            AssertConflict(fixture, 1);

            [MethodImpl(MethodImplOptions.NoInlining)]
            void ReserveAndCancel()
            {
                using EventManager.EventIdentityReservation other =
                    fixture.Manager.ReserveEventIdentity(Id(1), origin, second);
                reservation.Attach(fixture.Context, Event(1));
            }
        }

        /// <summary>
        /// Verifies that a reservation keeps an occurrence that its first source listed again and
        /// evicted once more.
        /// </summary>
        [Test]
        public void ReservationOutlivesAnIdentityThatWasListedAgain()
        {
            using var fixture = new ShareFixture(projected: 2);
            using EventManager.EventIdentityShare first = fixture.Manager.CreateEventIdentityShare();
            using EventManager.EventIdentityShare second = fixture.Manager.CreateEventIdentityShare();
            using EventManager.EventIdentityShare third = fixture.Manager.CreateEventIdentityShare();
            var origin = new Origin();
            using EventManager.EventIdentityReservation reservation = Evict(fixture, first, origin);
            using EventManager.EventIdentityReservation committed =
                fixture.Manager.ReserveEventIdentity(Id(1), origin, second);
            using EventManager.EventIdentityReservation pending =
                fixture.Manager.ReserveEventIdentity(Id(1), origin, third);
            committed.Attach(fixture.Context, Event(1));
            reservation.Attach(fixture.Context, Event(1));
            second.Dispose();
            first.Dispose();

            AssertConflict(fixture, 1);
            pending.Attach(fixture.Context, Event(1));
            Assert.That(third.Count, Is.EqualTo(1));
            third.Dispose();
            Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, Event(1)), Throws.Nothing);
        }

        /// <summary>
        /// Verifies that an occurrence that many sources report is listed once in each share, and
        /// stays listed until the last one is removed.
        /// </summary>
        [Test]
        public void ManySourcesKeepACommonIdentity()
        {
            using var fixture = new ShareFixture(projected: 4096);
            var shares = new List<EventManager.EventIdentityShare>();
            var origin = new Origin();
            for (int source = 0; source < 1000; source++)
            {
                EventManager.EventIdentityShare share = fixture.Manager.CreateEventIdentityShare();
                shares.Add(share);
                fixture.Project(share, 1, origin);
                fixture.Project(share, 1, origin);
            }
            Assert.That(shares.TrueForAll(share => share.Count == 1), Is.True);

            for (int source = 0; source < shares.Count - 1; source++)
            {
                shares[(source * 7) % shares.Count].Dispose();
            }
            AssertConflict(fixture, 1);
            shares.ForEach(share => share.Dispose());
            Assert.That(() => fixture.Manager.AdmitEvent(fixture.Context, Event(1)), Throws.Nothing);
        }

        private static EventManager.EventIdentityReservation Evict(
            ShareFixture fixture, EventManager.EventIdentityShare share, Origin origin)
        {
            EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(Id(1), origin, share);
            reservation.Attach(fixture.Context, Event(1));
            fixture.Project(share, 2);
            fixture.Project(share, 3);
            Assert.That(share.Count, Is.EqualTo(2));
            return reservation;
        }

        private static void AssertConflict(ShareFixture fixture, int id)
        {
            ServiceResultException? error = Assert.Throws<ServiceResultException>(
                () => fixture.Manager.AdmitEvent(fixture.Context, Event(id)));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        private static ByteString Id(int id)
        {
            return ByteString.From(BitConverter.GetBytes(id));
        }

        private static BaseEventState Event(int id)
        {
            var state = new BaseEventState(null) { TypeDefinitionId = ObjectTypeIds.BaseEventType };
            state.EventId = PropertyState<ByteString>.With<VariantBuilder>(state, Id(id));
            state.EventType = PropertyState<NodeId>.With<VariantBuilder>(state, ObjectTypeIds.BaseEventType);
            state.SourceNode = PropertyState<NodeId>.With<VariantBuilder>(state, ObjectIds.Server);
            state.SourceName = PropertyState<string>.With<VariantBuilder>(state, "Server");
            state.Time = PropertyState<DateTimeUtc>.With<VariantBuilder>(
                state, new DateTimeUtc(2026, 9, 18, 12, 0, 0));
            state.Message = PropertyState<LocalizedText>.With<VariantBuilder>(state, new LocalizedText("Event"));
            state.Severity = PropertyState<ushort>.With<VariantBuilder>(state, (ushort)500);
            return state;
        }

        private sealed class Origin : IEventIdentitySource
        {
            public bool IsSameOccurrence(IEventIdentitySource other)
            {
                return ReferenceEquals(this, other);
            }
        }

        private sealed class ShareFixture : IDisposable
        {
            public ShareFixture(int projected, int native = 16)
            {
                Mock<IServerInternal> server = DeterministicServerMock.Create(out _);
                server.Setup(value => value.Telemetry).Returns(NUnitTelemetryContext.Create());
                Context = new ServerSystemContext(server.Object);
                Manager = new EventManager(server.Object, 8, 8, new EventIdentityAdmissionOptions
                {
                    MaxEventIdentities = native,
                    MaxProjectedEventIdentities = projected
                });
            }

            public EventManager Manager { get; }

            public ServerSystemContext Context { get; }

            public BaseEventState Project(EventManager.EventIdentityShare share, int id, Origin? origin = null)
            {
                EventManager.EventIdentityReservation reservation =
                    Manager.ReserveEventIdentity(Id(id), origin ?? new Origin(), share);
                BaseEventState projected = Event(id);
                reservation.Attach(Context, projected);
                m_owned.Add((reservation, projected));
                return projected;
            }

            public void Dispose()
            {
                Manager.Dispose();
            }

            private readonly List<(IDisposable, BaseEventState)> m_owned = [];
        }
    }
}
