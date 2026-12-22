// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Holds back the Error message and the close of a connection by a random time after
    /// its peer sent an invalid message (OPC 10000-2 §6.3), so that the response time does
    /// not tell the peer which check failed. One instance serves all channels of a listener.
    /// </summary>
    /// <remarks>
    /// A connection waiting for its delayed close has already left the channel table. The
    /// listener counts it against its channel limit through <see cref="PendingCloses"/> and
    /// closes it early with <see cref="TryCloseOldest"/> when a new connection needs the
    /// slot. It stays counted until the channel closed its transport and called
    /// <see cref="Pending.End"/>, because sending the Error message can take longer than the
    /// delay. At most <see cref="MaxPendingCloses"/> closes wait at a time, also without a
    /// channel limit; further connections are closed at once.
    /// </remarks>
    internal sealed class TransportErrorDelay
    {
        /// <summary>
        /// How many connections of a listener may wait for their delayed close.
        /// </summary>
        public const int MaxPendingCloses = 100;

        /// <summary>
        /// The longest delay that can be configured.
        /// </summary>
        public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Creates a delay that picks a random time from the inclusive range.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// The range is negative, reversed or exceeds <see cref="MaxDelay"/>.
        /// </exception>
        public TransportErrorDelay(TimeSpan minimum, TimeSpan maximum, TimeProvider? timeProvider = null)
        {
            if (maximum < TimeSpan.Zero || maximum > MaxDelay)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximum),
                    maximum,
                    "The maximum transport error delay must be between zero and ten seconds.");
            }
            if (minimum < TimeSpan.Zero || minimum > maximum)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(minimum),
                    minimum,
                    "The minimum transport error delay must be between zero and the maximum delay.");
            }
            m_minimum = minimum;
            m_maximum = maximum;
            m_timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <summary>
        /// Creates the delay a listener is configured for, or returns <c>null</c> when the
        /// maximum is zero (delay turned off) or the listener waits for reverse connections.
        /// </summary>
        public static TransportErrorDelay? Create(
            TransportListenerSettings settings,
            TimeProvider? timeProvider = null)
        {
            return settings.ReverseConnectListener || settings.MaxTransportErrorDelay == TimeSpan.Zero
                ? null
                : new TransportErrorDelay(
                    settings.MinTransportErrorDelay,
                    settings.MaxTransportErrorDelay,
                    timeProvider);
        }

        /// <summary>
        /// The connections that left the channel table and whose socket is still open, either
        /// waiting for the delay or sending the Error message.
        /// </summary>
        public int PendingCloses
        {
            get
            {
                lock (m_lock)
                {
                    return m_pendingCloses;
                }
            }
        }

        /// <summary>
        /// Starts a delay for the connection. When the connection closes after the delay,
        /// the caller must call <see cref="Pending.End"/> once the transport is closed.
        /// </summary>
        /// <param name="transport">The transport of the connection.</param>
        /// <param name="closes">
        /// Whether the connection closes after the delay. <c>false</c> when only the Error
        /// message is held back and the channel, which stays in the channel table, is kept
        /// for a reconnect.
        /// </param>
        /// <returns>
        /// The delay, or <c>null</c> when the connection must not wait because the listener
        /// stopped or too many connections are waiting already.
        /// </returns>
        public Pending? TryBegin(IUaSCByteTransport transport, bool closes)
        {
            Pending pending;
            lock (m_lock)
            {
                if (m_stopped || (closes && m_pendingCloses >= MaxPendingCloses))
                {
                    return null;
                }
                pending = new Pending(this, transport, closes);
                m_pending.AddLast(pending.Node);
                if (closes)
                {
                    m_pendingCloses++;
                }
            }
            pending.Elapsed = WaitAsync(pending, NextDelay());
            return pending;
        }

        /// <summary>
        /// Closes the connection that has waited longest for its delayed close, to make room
        /// for a new one. Its Error message is not sent.
        /// </summary>
        /// <param name="sharedCapacityOnly">
        /// Only close a connection that holds shared connection capacity.
        /// </param>
        /// <returns><c>false</c> when no such connection is waiting.</returns>
        public bool TryCloseOldest(bool sharedCapacityOnly = false)
        {
            Pending? oldest = null;
            lock (m_lock)
            {
                foreach (Pending pending in m_pending)
                {
                    if (pending.Closes &&
                        (!sharedCapacityOnly ||
                            UaScConnectionAdmission.Lease.CanRelieveSharedCapacity(pending.Transport)))
                    {
                        oldest = pending;
                        break;
                    }
                }
                if (oldest == null)
                {
                    return false;
                }
                RemoveCore(oldest);
            }
            Close(oldest);
            return true;
        }

        /// <summary>
        /// Closes the waiting connections and refuses further delays until
        /// <see cref="Start"/> is called.
        /// </summary>
        public void Stop()
        {
            Pending[] pending;
            lock (m_lock)
            {
                m_stopped = true;
                pending = [.. m_pending];
                foreach (Pending entry in pending)
                {
                    RemoveCore(entry);
                }
            }
            foreach (Pending entry in pending)
            {
                Close(entry);
            }
        }

        /// <summary>
        /// Allows delays again after <see cref="Stop"/>.
        /// </summary>
        public void Start()
        {
            lock (m_lock)
            {
                m_stopped = false;
            }
        }

        /// <summary>
        /// Returns a random delay of the configured range.
        /// </summary>
        internal TimeSpan NextDelay()
        {
            long range = m_maximum.Ticks - m_minimum.Ticks;
            if (range == 0)
            {
                return m_minimum;
            }
            // The range has at most 27 bits, so the modulo bias of a 63 bit value is irrelevant.
            long random = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(sizeof(long)), 0) & long.MaxValue;
            return m_minimum + TimeSpan.FromTicks(random % (range + 1));
        }

        private void Remove(Pending pending)
        {
            lock (m_lock)
            {
                RemoveCore(pending);
            }
        }

        private async Task<bool> WaitAsync(Pending pending, TimeSpan delay)
        {
            using var cts = new CancellationTokenSource();
            Task elapsed = m_timeProvider.Delay(delay, cts.Token);
            if (await Task.WhenAny(elapsed, pending.Ended).ConfigureAwait(false) != elapsed)
            {
                // releases the timer
                cts.Cancel();
                return false;
            }
            lock (m_lock)
            {
                // The socket of a closing connection is still open: it stays listed until
                // the transport is closed. Not listed any more when the delay was ended early.
                return pending.Closes ? pending.Node.List != null : RemoveCore(pending);
            }
        }

        private bool RemoveCore(Pending pending)
        {
            if (pending.Node.List == null)
            {
                return false;
            }
            m_pending.Remove(pending.Node);
            if (pending.Closes)
            {
                m_pendingCloses--;
            }
            return true;
        }

        private static void Close(Pending pending)
        {
            try
            {
                if (pending.Closes)
                {
                    // Releases the socket and its admission before the caller goes on.
                    pending.Transport.Close();
                }
            }
            finally
            {
                pending.End();
            }
        }

        /// <summary>
        /// One connection that waits.
        /// </summary>
        internal sealed class Pending
        {
            public Pending(TransportErrorDelay owner, IUaSCByteTransport transport, bool closes)
            {
                m_owner = owner;
                Transport = transport;
                Closes = closes;
                Node = new LinkedListNode<Pending>(this);
            }

            /// <summary>
            /// The transport of the connection.
            /// </summary>
            public IUaSCByteTransport Transport { get; }

            /// <summary>
            /// Whether the connection closes after the delay.
            /// </summary>
            public bool Closes { get; }

            /// <summary>
            /// Completes with <c>true</c> once the delay elapsed, or with <c>false</c> when
            /// it was ended early and the Error message must not be sent. Never faults.
            /// </summary>
            public Task<bool> Elapsed { get; set; } = Task.FromResult(true);

            /// <summary>
            /// The entry of the connection in the list of waiting connections.
            /// </summary>
            public LinkedListNode<Pending> Node { get; }

            /// <summary>
            /// Completes when the delay is ended.
            /// </summary>
            public Task Ended => m_ended.Task;

            /// <summary>
            /// Stops counting the connection, because its transport is closed or because
            /// another path took it over. Ends the delay if it did not elapse yet.
            /// </summary>
            public void End()
            {
                m_owner.Remove(this);
                m_ended.TrySetResult(true);
            }

            private readonly TransportErrorDelay m_owner;

            private readonly TaskCompletionSource<bool> m_ended =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly Lock m_lock = new();
        private readonly LinkedList<Pending> m_pending = new();
        private readonly TimeSpan m_minimum;
        private readonly TimeSpan m_maximum;
        private readonly TimeProvider m_timeProvider;
        private int m_pendingCloses;
        private bool m_stopped;
    }
}
