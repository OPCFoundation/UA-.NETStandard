// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using Moq;
using NUnit.Framework;
using Opc.Ua.Lds.Server;

namespace Opc.Ua.Lds.Tests
{
    /// <summary>
    /// Tests who keeps the prune timer of <see cref="RegisteredServerStore"/> running.
    /// </summary>
    [TestFixture]
    [Category("LDS")]
    public class RegisteredServerStorePruneTimerTests
    {
        [Test]
        public void TimerStopsWithTheLastLease()
        {
            var time = new TestTimeProvider();
            using var store = new RegisteredServerStore(logger: null, time);

            IDisposable first = store.AcquirePruneTimer();
            IDisposable second = store.AcquirePruneTimer();
            Assert.That(time.RunningTimers, Is.EqualTo(1));
            first.Dispose();
            first.Dispose();
            Assert.That(time.RunningTimers, Is.EqualTo(1), "a lease is released only once");
            second.Dispose();
            Assert.That(time.RunningTimers, Is.Zero);
        }

        [Test]
        public void FailedTimerCreationRecordsNoOwner([Values] bool explicitStart)
        {
            var time = new TestTimeProvider { Fails = true };
            using var store = new RegisteredServerStore(logger: null, time);
            Assert.That(
                () =>
                {
                    if (explicitStart)
                    {
                        store.StartPruneTimer();
                    }
                    else
                    {
                        store.AcquirePruneTimer();
                    }
                },
                Throws.InvalidOperationException);

            time.Fails = false;
            store.AcquirePruneTimer().Dispose();
            Assert.That(time.RunningTimers, Is.Zero);
        }

        [Test]
        public void FailedTimerCreationKeepsTheRunningTimer()
        {
            var time = new TestTimeProvider();
            using var store = new RegisteredServerStore(logger: null, time);
            using IDisposable lease = store.AcquirePruneTimer();

            time.Fails = true;
            Assert.That(() => store.StartPruneTimer(), Throws.InvalidOperationException);
            Assert.That(time.RunningTimers, Is.EqualTo(1));
        }

        /// <summary>
        /// Counts the timers that were created and not disposed.
        /// </summary>
        private sealed class TestTimeProvider : TimeProvider
        {
            public bool Fails { get; set; }

            public int RunningTimers { get; private set; }

            public override ITimer CreateTimer(
                TimerCallback callback,
                object? state,
                TimeSpan dueTime,
                TimeSpan period)
            {
                if (Fails)
                {
                    throw new InvalidOperationException("no timer");
                }
                RunningTimers++;
                bool disposed = false;
                var timer = new Mock<ITimer>();
                timer.Setup(t => t.Dispose()).Callback(() =>
                {
                    if (!disposed)
                    {
                        disposed = true;
                        RunningTimers--;
                    }
                });
                return timer.Object;
            }
        }
    }
}
