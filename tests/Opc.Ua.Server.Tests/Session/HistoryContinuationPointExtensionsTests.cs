// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Covers the context-bound history continuation API outside a dispatched HistoryRead.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Parallelizable(ParallelScope.All)]
    public sealed class HistoryContinuationPointExtensionsTests
    {
        /// <summary>
        /// The asynchronous save and restore round-trip a point through the built-in session store.
        /// </summary>
        [Test]
        public async Task AsyncSaveAndRestoreRoundTripThroughSessionStoreAsync()
        {
            var points = new SessionContinuationPoints(() => new NodeId(1, 1), 1, 2, null);
            using OperationContext context = CreateContext(points);
            var point = new TrackingPoint();

            await context.SaveHistoryContinuationPointAsync(point).ConfigureAwait(false);
            IHistoryContinuationPoint? restored = await context
                .RestoreHistoryContinuationPointAsync(ToByteString(point.Id)).ConfigureAwait(false);

            Assert.That(restored, Is.SameAs(point));
            Assert.That(
                await context.RestoreHistoryContinuationPointAsync(ToByteString(point.Id)).ConfigureAwait(false),
                Is.Null);
            restored!.Dispose();
            points.Clear();
        }

        /// <summary>
        /// The synchronous save and restore round-trip a point through the built-in session store.
        /// </summary>
        [Test]
        public void SaveAndRestoreRoundTripThroughSessionStore()
        {
            var points = new SessionContinuationPoints(() => new NodeId(1, 1), 1, 2, null);
            using OperationContext context = CreateContext(points);
            var point = new TrackingPoint();

            context.SaveHistoryContinuationPoint(point);

            Assert.That(context.RestoreHistoryContinuationPoint(ToByteString(point.Id)), Is.SameAs(point));
            Assert.That(context.RestoreHistoryContinuationPoint(ToByteString(point.Id)), Is.Null);
            point.Dispose();
            points.Clear();
        }

        /// <summary>
        /// A custom session store has no request-bound overload, so the calls fall back to its own members.
        /// </summary>
        [Test]
        public async Task CustomStoreReceivesTheContextFreeCallsAsync()
        {
            var store = new Mock<ISessionContinuationPoints>();
            var point = new TrackingPoint();
            ByteString token = ToByteString(point.Id);
#pragma warning disable CS0618 // The fallback targets the obsolete members.
            store.Setup(value => value.RestoreHistory(token)).Returns(point);
            store.Setup(value => value.RestoreHistoryAsync(token, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IHistoryContinuationPoint?>(point));
            store.Setup(value => value.SaveHistoryAsync(point, It.IsAny<CancellationToken>()))
                .Returns(default(ValueTask));
            using OperationContext context = CreateContext(store.Object);

            context.SaveHistoryContinuationPoint(point);
            await context.SaveHistoryContinuationPointAsync(point).ConfigureAwait(false);
            Assert.That(context.RestoreHistoryContinuationPoint(token), Is.SameAs(point));
            Assert.That(
                await context.RestoreHistoryContinuationPointAsync(token).ConfigureAwait(false),
                Is.SameAs(point));

            store.Verify(value => value.SaveHistory(point), Times.Once);
            store.Verify(value => value.SaveHistoryAsync(point, It.IsAny<CancellationToken>()), Times.Once);
            store.Verify(value => value.RestoreHistory(token), Times.Once);
            store.Verify(value => value.RestoreHistoryAsync(token, It.IsAny<CancellationToken>()), Times.Once);
#pragma warning restore CS0618
        }

        /// <summary>
        /// Without a session a save disposes the point it was given and fails, and a restore finds nothing.
        /// </summary>
        [Test]
        public async Task SessionlessContextDisposesSavedPointAndRestoresNothingAsync()
        {
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.HistoryRead, RequestLifetime.None);
            var point = new TrackingPoint();
            var asyncPoint = new TrackingPoint();
            ByteString token = ToByteString(point.Id);

            ServiceResultException? failure = Assert.Throws<ServiceResultException>(
                () => context.SaveHistoryContinuationPoint(point));
            ServiceResultException? asyncFailure = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await context.SaveHistoryContinuationPointAsync(asyncPoint).ConfigureAwait(false))
                .ConfigureAwait(false);

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
            Assert.That(asyncFailure!.StatusCode, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
            Assert.That(point.DisposeCount, Is.EqualTo(1));
            Assert.That(asyncPoint.DisposeCount, Is.EqualTo(1));
            Assert.That(context.RestoreHistoryContinuationPoint(token), Is.Null);
            Assert.That(await context.RestoreHistoryContinuationPointAsync(token).ConfigureAwait(false), Is.Null);
        }

        /// <summary>
        /// Null arguments are rejected, and a save without a context still disposes the point it was given.
        /// </summary>
        [Test]
        public void NullArgumentsAreRejected()
        {
            var points = new SessionContinuationPoints(() => new NodeId(1, 1), 1, 2, null);
            using OperationContext context = CreateContext(points);
            var point = new TrackingPoint();

            Assert.Throws<ArgumentNullException>(() => context.SaveHistoryContinuationPoint(null!));
            Assert.Throws<ArgumentNullException>(() => _ = context.SaveHistoryContinuationPointAsync(null!).AsTask());
            Assert.Throws<ArgumentNullException>(() => ((OperationContext)null!).SaveHistoryContinuationPoint(point));
            Assert.That(point.DisposeCount, Is.EqualTo(1));
            Assert.Throws<ArgumentNullException>(
                () => ((OperationContext)null!).RestoreHistoryContinuationPoint(ByteString.Empty));
            Assert.Throws<ArgumentNullException>(
                () => _ = ((OperationContext)null!).RestoreHistoryContinuationPointAsync(ByteString.Empty).AsTask());
            points.Clear();
        }

        private static OperationContext CreateContext(ISessionContinuationPoints points)
        {
            var session = new Mock<ISession>();
            session.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
            session.SetupGet(value => value.ContinuationPoints).Returns(points);
            return new OperationContext(
                new RequestHeader(), null!, RequestType.HistoryRead, RequestLifetime.None, session.Object);
        }

        private static ByteString ToByteString(Guid id)
        {
            return new ByteString(id.ToByteArray());
        }

        private sealed class TrackingPoint : IHistoryContinuationPoint
        {
            public Guid Id { get; } = Guid.NewGuid();

            public int DisposeCount { get; private set; }

            public void Dispose()
            {
                DisposeCount++;
            }
        }
    }
}
