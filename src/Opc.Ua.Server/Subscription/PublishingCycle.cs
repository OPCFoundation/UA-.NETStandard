// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The publishing timer of one subscription with its keep-alive and lifetime counters
    /// (OPC 10000-4 §5.14.1.2).
    /// </summary>
    /// <remarks>
    /// Has no lock of its own: the subscription calls every member under its lock. Counter
    /// changes are recorded in the diagnostics, whose lock is a leaf.
    /// </remarks>
    internal sealed class PublishingCycle
    {
        /// <summary>
        /// Starts the publishing timer.
        /// </summary>
        /// <param name="timeProvider">The clock of the publishing timer.</param>
        /// <param name="diagnostics">Records the counters.</param>
        /// <param name="publishingInterval">The publishing interval in milliseconds.</param>
        /// <param name="maxLifetimeCount">The maximum lifetime count.</param>
        /// <param name="maxKeepAliveCount">The maximum keep-alive count.</param>
        /// <param name="publishingEnabled">Whether publishing is enabled.</param>
        /// <param name="lifetimeCount">The initial lifetime counter.</param>
        /// <param name="keepAliveCount">The initial keep-alive counter.</param>
        public PublishingCycle(
            TimeProvider timeProvider,
            SubscriptionDiagnosticsRecorder diagnostics,
            double publishingInterval,
            uint maxLifetimeCount,
            uint maxKeepAliveCount,
            bool publishingEnabled,
            uint lifetimeCount,
            uint keepAliveCount)
        {
            m_timeProvider = timeProvider;
            m_diagnostics = diagnostics;
            m_publishingInterval = publishingInterval;
            m_maxLifetimeCount = maxLifetimeCount;
            m_maxKeepAliveCount = maxKeepAliveCount;
            PublishingEnabled = publishingEnabled;
            m_lifetimeCounter = lifetimeCount;
            m_keepAliveCounter = keepAliveCount;
            m_publishTimerExpiry = timeProvider.GetTimestampMilliseconds() + (long)publishingInterval;
        }

        /// <summary>
        /// The publishing interval in milliseconds.
        /// </summary>
        public double PublishingInterval => m_publishingInterval;

        /// <summary>
        /// The maximum lifetime count.
        /// </summary>
        public uint MaxLifetimeCount => m_maxLifetimeCount;

        /// <summary>
        /// The maximum keep-alive count.
        /// </summary>
        public uint MaxKeepAliveCount => m_maxKeepAliveCount;

        /// <summary>
        /// The publishing cycles since the client last showed that it is alive.
        /// </summary>
        public uint LifetimeCount => m_lifetimeCounter;

        /// <summary>
        /// The publishing cycles since the last message.
        /// </summary>
        public uint KeepAliveCount => m_keepAliveCounter;

        /// <summary>
        /// Whether notifications are published.
        /// </summary>
        public bool PublishingEnabled { get; private set; }

        /// <summary>
        /// Whether the subscription has something to send and waits for a Publish request.
        /// </summary>
        public bool WaitingForPublish
        {
            get => m_waitingForPublish;
            set => m_waitingForPublish = value;
        }

        /// <summary>
        /// Whether a keep-alive has to be sent when there are no notifications.
        /// </summary>
        public bool IsKeepAliveDue => m_keepAliveCounter >= m_maxKeepAliveCount;

        /// <summary>
        /// Advances the timer and the counters when the publishing timer has expired.
        /// </summary>
        /// <param name="publishRequestQueued">Whether the session has a Publish request queued.</param>
        /// <param name="state">The state of the subscription when the method returns <c>false</c>.</param>
        /// <returns>
        /// <c>true</c> when a publishing cycle ended and the caller has to look for
        /// notifications; <c>false</c> when the timer has not expired or the lifetime has.
        /// </returns>
        public bool TryEndCycle(bool publishRequestQueued, out PublishingState state)
        {
            long currentTime = m_timeProvider.GetTimestampMilliseconds();

            // check if publish interval has elapsed; a sweep that runs exactly at the
            // deadline counts as elapsed.
            if (m_publishTimerExpiry > currentTime)
            {
                state = m_waitingForPublish ? PublishingState.WaitingForPublish : PublishingState.Idle;
                return false;
            }

            // set next expiry time. The publish timer sweep runs on its own cadence, and
            // when it runs at the publishing interval a sweep that wakes a little late
            // can find the subscription a whole interval behind. Advancing by one
            // interval keeps that expiry due for the next sweep instead of dropping a
            // publishing cycle; only a subscription that is still behind by a whole
            // interval after that (a stalled sweep) skips the missed expiries.
            long publishingInterval = (long)m_publishingInterval;
            m_publishTimerExpiry += publishingInterval;
            if (m_publishTimerExpiry <= currentTime - publishingInterval)
            {
                while (m_publishTimerExpiry <= currentTime)
                {
                    m_publishTimerExpiry += publishingInterval;
                }
            }

            // OPC 10000-4 §5.14.1.2 row 27: the LifetimeCounter is decremented when the
            // publishing timer expires while no Publish request is queued
            // (PublishingReqQueued == FALSE) and reset while one is queued, in the NORMAL,
            // LATE and KEEPALIVE states alike. It is also reset when a NotificationMessage
            // or keep-alive is sent or a request acknowledges a message, so it only
            // reaches MaxLifetimeCount when the client has stopped sending Publish
            // requests. A subscription already waiting for a request (LATE) did not get
            // the queued one, so it keeps counting.
            if (publishRequestQueued && !m_waitingForPublish)
            {
                m_lifetimeCounter = 0;
            }
            else
            {
                m_lifetimeCounter++;
            }

            // A subscription that was already waiting for a Publish request when the
            // timer expired has entered the LATE state; count the entry only once per
            // episode (Part 5 §12.15 latePublishRequestCount).
            bool enteredLate = m_waitingForPublish && !m_isLate;
            m_isLate = m_waitingForPublish;

            m_diagnostics.RecordPublishTimerExpired(m_lifetimeCounter, enteredLate);

            if (m_lifetimeCounter >= m_maxLifetimeCount)
            {
                state = PublishingState.Expired;
                return false;
            }

            m_keepAliveCounter++;
            m_diagnostics.SetKeepAliveCount(m_keepAliveCounter);

            state = PublishingState.Idle;
            return true;
        }

        /// <summary>
        /// Resets the lifetime counter, because the client used the subscription.
        /// </summary>
        public void ResetLifetime()
        {
            m_lifetimeCounter = 0;
            m_diagnostics.SetLifetimeCount(0);
        }

        /// <summary>
        /// Resets the counters after a message was returned to the client.
        /// </summary>
        /// <param name="moreNotifications">Whether the subscription has more to send.</param>
        public void OnMessagePublished(bool moreNotifications)
        {
            ResetKeepAlive();
            m_waitingForPublish = moreNotifications;
            m_isLate = false;
            ResetLifetime();
        }

        /// <summary>
        /// Changes the parameters; a new publishing interval restarts the timer.
        /// </summary>
        public void Modify(double publishingInterval, uint maxLifetimeCount, uint maxKeepAliveCount)
        {
            m_maxLifetimeCount = maxLifetimeCount;

            if (publishingInterval != m_publishingInterval)
            {
                m_publishingInterval = publishingInterval;
                m_publishTimerExpiry = m_timeProvider.GetTimestampMilliseconds() + (long)publishingInterval;
                ResetKeepAlive();
            }

            m_maxKeepAliveCount = maxKeepAliveCount;
        }

        /// <summary>
        /// Enables or disables publishing.
        /// </summary>
        public void SetPublishingEnabled(bool publishingEnabled)
        {
            if (publishingEnabled != PublishingEnabled)
            {
                PublishingEnabled = publishingEnabled;
                m_diagnostics.RecordPublishingMode(publishingEnabled);
            }
        }

        /// <summary>
        /// Sets the lifetime of a subscription that became durable.
        /// </summary>
        public void SetDurableLifetime(uint maxLifetimeCount)
        {
            // the lifetime must be at least three keep-alive intervals (Part 4
            // 5.14.2.2), or the subscription expires before its keep-alive is due.
            ulong minimumLifetimeCount = 3UL * m_maxKeepAliveCount;
            m_maxLifetimeCount = (uint)Math.Min(
                uint.MaxValue,
                Math.Max(maxLifetimeCount, minimumLifetimeCount));

            m_diagnostics.RecordDurable(m_maxLifetimeCount);
        }

        private void ResetKeepAlive()
        {
            m_keepAliveCounter = 0;
            m_diagnostics.SetKeepAliveCount(0);
        }

        private readonly TimeProvider m_timeProvider;
        private readonly SubscriptionDiagnosticsRecorder m_diagnostics;
        private double m_publishingInterval;
        private uint m_maxLifetimeCount;
        private uint m_maxKeepAliveCount;
        private long m_publishTimerExpiry;
        private uint m_keepAliveCounter;
        private uint m_lifetimeCounter;
        private bool m_waitingForPublish;
        private bool m_isLate;
    }
}
