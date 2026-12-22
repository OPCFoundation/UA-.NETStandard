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
        /// A custom session store receives the context of the HistoryRead request with every call.
        /// </summary>
        [Test]
        public async Task CustomStoreReceivesTheOperationContextAsync()
        {
            var store = new Mock<ISessionContinuationPoints>();
            var point = new TrackingPoint();
            ByteString token = ToByteString(point.Id);
            using OperationContext context = CreateContext(store.Object);
            store.Setup(value => value.RestoreHistoryAsync(context, token, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IHistoryContinuationPoint?>(point));
            store.Setup(value => value.SaveHistoryAsync(context, point, It.IsAny<CancellationToken>()))
                .Returns(default(ValueTask));

            await context.SaveHistoryContinuationPointAsync(point).ConfigureAwait(false);
            Assert.That(
                await context.RestoreHistoryContinuationPointAsync(token).ConfigureAwait(false),
                Is.SameAs(point));

            store.Verify(value => value.SaveHistoryAsync(context, point, It.IsAny<CancellationToken>()), Times.Once);
            store.Verify(
                value => value.RestoreHistoryAsync(context, token, It.IsAny<CancellationToken>()),
                Times.Once);
        }

        /// <summary>
        /// The built-in store rejects a null context and disposes the point it was given.
        /// </summary>
        [Test]
        public void SessionStoreRejectsNullContext()
        {
            var points = new SessionContinuationPoints(() => new NodeId(1, 1), 1, 2, null);
            var point = new TrackingPoint();

            Assert.That(
                () => _ = ((ISessionContinuationPoints)points).SaveHistoryAsync(null!, point).AsTask(),
                Throws.ArgumentNullException);
            Assert.That(point.DisposeCount, Is.EqualTo(1));
            Assert.That(
                () => _ = ((ISessionContinuationPoints)points).RestoreHistoryAsync(null!, ToByteString(point.Id)).AsTask(),
                Throws.ArgumentNullException);
            points.Clear();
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
            ByteString token = ToByteString(point.Id);

            ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await context.SaveHistoryContinuationPointAsync(point).ConfigureAwait(false))
                .ConfigureAwait(false);

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
            Assert.That(point.DisposeCount, Is.EqualTo(1));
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

            Assert.Throws<ArgumentNullException>(() => _ = context.SaveHistoryContinuationPointAsync(null!).AsTask());
            Assert.Throws<ArgumentNullException>(
                () => _ = ((OperationContext)null!).SaveHistoryContinuationPointAsync(point).AsTask());
            Assert.That(point.DisposeCount, Is.EqualTo(1));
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
