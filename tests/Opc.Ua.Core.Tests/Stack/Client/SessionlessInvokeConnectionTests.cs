// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Core.Tests.Stack.Client
{
    /// <summary>
    /// Tests <see cref="SessionlessInvokeConnection"/>.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("SessionLess")]
    [Parallelizable]
    public sealed class SessionlessInvokeConnectionTests
    {
        [Test]
        public void AReplacedConnectionIsLost()
        {
            var first = new SessionlessInvokeConnection();
            SessionlessInvokeConnection connection = first;

            SessionlessInvokeConnection.Replace(ref connection);

            Assert.That(connection, Is.Not.SameAs(first));
            Assert.That(first.IsLost, Is.True);
            Assert.That(connection.IsLost, Is.False);
        }

        /// <summary>
        /// A channel that can tell whether it still has the connection is asked each time.
        /// </summary>
        [Test]
        public void AConnectionTheChannelNoLongerHasIsLost()
        {
            bool isCurrent = true;
            var connection = new SessionlessInvokeConnection();
            SessionlessInvokeConnection.Replace(ref connection, () => isCurrent);
            Assert.That(connection.IsLost, Is.False);

            isCurrent = false;
            Assert.That(connection.IsLost, Is.True);

            isCurrent = true;
            connection.Lose();
            Assert.That(connection.IsLost, Is.True);
        }

        /// <summary>
        /// Whoever sees the new connection must not take the old one for valid any more: a request
        /// with the indexes of the old connection could be sent over the new one.
        /// </summary>
        [Test]
        public async Task AConnectionIsLostBeforeItIsReplacedAsync()
        {
            const int replacements = 500_000;
            var connection = new SessionlessInvokeConnection();
            bool isDone = false;
            int validAfterReplacement = 0;
            using var watching = new ManualResetEventSlim();
            var watch = Task.Run(() =>
            {
                SessionlessInvokeConnection last = Volatile.Read(ref connection);
                watching.Set();
                while (!Volatile.Read(ref isDone))
                {
                    SessionlessInvokeConnection current = Volatile.Read(ref connection);
                    if (!ReferenceEquals(current, last) && !last.IsLost)
                    {
                        validAfterReplacement++;
                    }
                    last = current;
                }
            });
            watching.Wait();

            await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                for (int ii = 0; ii < replacements; ii++)
                {
                    SessionlessInvokeConnection.Replace(ref connection);
                }
            }))).ConfigureAwait(false);
            Volatile.Write(ref isDone, true);
            await watch.ConfigureAwait(false);

            Assert.That(validAfterReplacement, Is.Zero);
        }
    }
}
