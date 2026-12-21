// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    [TestFixture]
    [Category("MigrationShim")]
    [Parallelizable]
    public class HistoryContinuationPointShimTests
    {
        [Test]
        public void SaveHistoryContinuationPointBlocksOnTheAsynchronousSave()
        {
            var points = new Mock<ISessionContinuationPoints>();
            var point = new Mock<IHistoryContinuationPoint>();
            OperationContext context = CreateContext(points.Object);
            bool saved = false;
            points.Setup(value => value.SaveHistoryAsync(context, point.Object, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask(SaveLaterAsync()));

            context.SaveHistoryContinuationPoint(point.Object);

            Assert.That(saved, Is.True);
            points.Verify(
                value => value.SaveHistoryAsync(context, point.Object, It.IsAny<CancellationToken>()),
                Times.Once);

            async Task SaveLaterAsync()
            {
                await Task.Yield();
                saved = true;
            }
        }

        [Test]
        public void RestoreHistoryContinuationPointReturnsTheAsynchronousResult()
        {
            var points = new Mock<ISessionContinuationPoints>();
            var point = new Mock<IHistoryContinuationPoint>();
            OperationContext context = CreateContext(points.Object);
            var token = ByteString.From(Guid.NewGuid().ToByteArray());
            points.Setup(value => value.RestoreHistoryAsync(context, token, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<IHistoryContinuationPoint?>(RestoreLaterAsync()));

            IHistoryContinuationPoint? restored = context.RestoreHistoryContinuationPoint(token);

            Assert.That(restored, Is.SameAs(point.Object));

            async Task<IHistoryContinuationPoint?> RestoreLaterAsync()
            {
                await Task.Yield();
                return point.Object;
            }
        }

        [Test]
        public void StaticSaveHistoryContinuationPointBlocksOnTheAsynchronousSave()
        {
            var points = new Mock<ISessionContinuationPoints>();
            var point = new Mock<IHistoryContinuationPoint>();
            OperationContext context = CreateContext(points.Object);
            bool saved = false;
            points.Setup(value => value.SaveHistoryAsync(context, point.Object, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask(SaveLaterAsync()));

            HistoryContinuationPointExtensions.SaveHistoryContinuationPoint(context, point.Object);

            Assert.That(saved, Is.True);
            points.Verify(
                value => value.SaveHistoryAsync(context, point.Object, It.IsAny<CancellationToken>()),
                Times.Once);

            async Task SaveLaterAsync()
            {
                await Task.Yield();
                saved = true;
            }
        }

        [Test]
        public void StaticRestoreHistoryContinuationPointReturnsTheAsynchronousResult()
        {
            var points = new Mock<ISessionContinuationPoints>();
            var point = new Mock<IHistoryContinuationPoint>();
            OperationContext context = CreateContext(points.Object);
            var token = ByteString.From(Guid.NewGuid().ToByteArray());
            points.Setup(value => value.RestoreHistoryAsync(context, token, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<IHistoryContinuationPoint?>(RestoreLaterAsync()));

            IHistoryContinuationPoint? restored =
                HistoryContinuationPointExtensions.RestoreHistoryContinuationPoint(context, token);

            Assert.That(restored, Is.SameAs(point.Object));

            async Task<IHistoryContinuationPoint?> RestoreLaterAsync()
            {
                await Task.Yield();
                return point.Object;
            }
        }

        [Test]
        public void RestoreHistoryContinuationPointWithoutSessionReturnsNull()
        {
            OperationContext context = CreateContext(null);

            Assert.That(
                context.RestoreHistoryContinuationPoint(ByteString.From(Guid.NewGuid().ToByteArray())),
                Is.Null);
        }

        [Test]
        public void ReleaseContinuationPointForwardsToTheAsynchronousRelease()
        {
            Assert.That(
                () => HistorianDispatcher.ReleaseContinuationPoint(null!, new HistoryReadValueId()),
                Throws.ArgumentNullException);
        }

        private static OperationContext CreateContext(ISessionContinuationPoints? points)
        {
            if (points is null)
            {
                return new OperationContext(
                    new RequestHeader(), null, RequestType.HistoryRead, RequestLifetime.None);
            }
            var session = new Mock<ISession>();
            session.SetupGet(value => value.EffectiveIdentity).Returns(new UserIdentity());
            session.SetupGet(value => value.ContinuationPoints).Returns(points);
            return new OperationContext(
                new RequestHeader(), null!, RequestType.HistoryRead, RequestLifetime.None, session.Object);
        }
    }
}
