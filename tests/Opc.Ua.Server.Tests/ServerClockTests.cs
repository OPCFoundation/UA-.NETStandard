// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Tests.NodeManager;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies that the server components take the clock from
    /// <see cref="IServerContext.TimeProvider"/>. The mocked servers do not implement
    /// <see cref="ITimeProviderProvider"/>, so a probe for it would find no clock.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Parallelizable]
    public sealed class ServerClockTests
    {
        private static readonly DateTimeOffset s_now = new(2001, 2, 3, 4, 5, 6, TimeSpan.Zero);

        [Test]
        public void StagingFacadeForwardsTheClockOfTheServer()
        {
            var clock = new FakeTimeProvider(s_now);
            Mock<IServerInternal> server = DeterministicServerMock.Create(out _, clock);
            Assert.That(server.Object, Is.Not.InstanceOf<ITimeProviderProvider>());

            using ChangePreparer.StagingServer facade = new ChangePreparer(server.Object).CreateServer();

            Assert.That(((IServerContext)facade).TimeProvider, Is.SameAs(clock));
            Assert.That(facade.AsNodeProviderContext().TimeProvider, Is.SameAs(clock));
        }

        [Test]
        public void ProviderContextForwardsTheClockOfTheServer()
        {
            var clock = new FakeTimeProvider(s_now);
            Mock<IServerInternal> server = DeterministicServerMock.Create(out _, clock);

            Assert.That(server.Object.AsNodeProviderContext().TimeProvider, Is.SameAs(clock));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AggregateRevisionUsesTheClockOfTheServer(bool throughFacade)
        {
            var clock = new FakeTimeProvider(s_now);
            Mock<IServerInternal> server = DeterministicServerMock.Create(out _, clock);
            using var aggregates = new AggregateManager(server.Object);
            server.SetupGet(value => value.AggregateManager).Returns(aggregates);
            using ChangePreparer.StagingServer facade = new ChangePreparer(server.Object).CreateServer();
            var filter = new ServerAggregateFilter
            {
                ProcessingInterval = 1000,
                StartTime = DateTimeUtc.MinValue,
                AggregateConfiguration = new AggregateConfiguration()
            };

            MonitoredItemFilterValidation.ReviseDefaultAggregate(
                throughFacade ? facade : server.Object,
                samplingInterval: 1000,
                queueSize: 10,
                filter);

            Assert.That((DateTime)filter.StartTime, Is.LessThanOrEqualTo(s_now.UtcDateTime));
            Assert.That((DateTime)filter.StartTime, Is.GreaterThan(s_now.UtcDateTime.AddMinutes(-1)));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExplicitClockTakesPrecedenceOverTheClockOfTheServer(bool useExplicit)
        {
            var serverClock = new CountingTimeProvider();
            var explicitClock = new CountingTimeProvider();
            Mock<IServerInternal> server = DeterministicServerMock.Create(out _, serverClock);
            using var requests = new RequestManager(server.Object, useExplicit ? explicitClock : null);
            using var lifetime = new RequestLifetime();
            var session = new Mock<ISession>();
            session.SetupGet(value => value.Id).Returns(new NodeId(1));

            requests.RequestReceived(new OperationContext(
                new RequestHeader { TimeoutHint = 60000, Timestamp = DateTime.UtcNow },
                null!,
                RequestType.Read,
                lifetime,
                session.Object));

            Assert.That(explicitClock.Timers, Is.EqualTo(useExplicit ? 1 : 0));
            Assert.That(serverClock.Timers, Is.EqualTo(useExplicit ? 0 : 1));
        }

        private sealed class CountingTimeProvider : TimeProvider
        {
            public int Timers { get; private set; }

            public override System.Threading.ITimer CreateTimer(
                System.Threading.TimerCallback callback,
                object? state,
                TimeSpan dueTime,
                TimeSpan period)
            {
                Timers++;
                return base.CreateTimer(callback, state, dueTime, period);
            }
        }
    }
}
