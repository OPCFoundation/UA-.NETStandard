// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The configured limits of the subscription parameters and the default revision of the
    /// parameters a client requests. Immutable, so it needs no lock.
    /// </summary>
    internal sealed class SubscriptionRevisionLimits
    {
        /// <summary>
        /// Reads the limits from the server configuration.
        /// </summary>
        public SubscriptionRevisionLimits(ServerConfiguration configuration)
        {
            m_minPublishingInterval = configuration.MinPublishingInterval;
            m_maxPublishingInterval = configuration.MaxPublishingInterval;
            m_publishingResolution = configuration.PublishingResolution;
            m_maxSubscriptionLifetime = (uint)configuration.MaxSubscriptionLifetime;
            m_maxDurableSubscriptionLifetimeInHours = (uint)configuration.MaxDurableSubscriptionLifetimeInHours;
            m_minSubscriptionLifetime = (uint)configuration.MinSubscriptionLifetime;
            m_maxNotificationsPerPublish = (uint)configuration.MaxNotificationsPerPublish;
        }

        /// <summary>
        /// Revises the publishing interval.
        /// </summary>
        public double RevisePublishingInterval(double publishingInterval)
        {
            if (double.IsNaN(publishingInterval) || publishingInterval < m_minPublishingInterval)
            {
                publishingInterval = m_minPublishingInterval;
            }

            if (publishingInterval > m_maxPublishingInterval)
            {
                publishingInterval = m_maxPublishingInterval;
            }

            if (publishingInterval < m_publishingResolution)
            {
                publishingInterval = m_publishingResolution;
            }

            if (publishingInterval % m_publishingResolution != 0)
            {
                publishingInterval =
                    ((((int)publishingInterval) / m_publishingResolution) + 1) *
                    m_publishingResolution;
            }

            return publishingInterval;
        }

        /// <summary>
        /// Revises the publishing interval down so that three publishing intervals fit in
        /// the maximum subscription lifetime. The lifetime is at least three keep-alive
        /// intervals (Part 4 5.14.2.2) and a keep-alive interval at least one publishing
        /// interval, so a longer publishing interval would make the revised lifetime exceed
        /// the configured maximum.
        /// </summary>
        public double LimitPublishingIntervalToLifetime(
            double publishingInterval,
            bool isDurableSubscription)
        {
            double maxPublishingInterval =
                GetMaximumLifetimeMilliseconds(isDurableSubscription) / 3.0;
            if (publishingInterval <= maxPublishingInterval)
            {
                return publishingInterval;
            }

            // round down to the resolution; a configuration that leaves no valid interval
            // keeps the smallest one the other limits allow.
            double limited = Math.Floor(maxPublishingInterval / m_publishingResolution) *
                m_publishingResolution;
            return Math.Max(limited, Math.Max(m_minPublishingInterval, m_publishingResolution));
        }

        /// <summary>
        /// Revises the keep alive count.
        /// </summary>
        public uint ReviseKeepAliveCount(
            double publishingInterval,
            uint keepAliveCount,
            bool isDurableSubscription)
        {
            // set default.
            if (keepAliveCount == 0)
            {
                keepAliveCount = 3;
            }

            ulong maxSubscriptionLifetime = GetMaximumLifetimeMilliseconds(isDurableSubscription);

            double keepAliveInterval = keepAliveCount * publishingInterval;

            // The lifetime is raised to at least three keep-alive intervals (Part 4
            // 5.14.2.2), so the keep-alive interval cannot be longer than a third of
            // the max subscription lifetime or the revised lifetime would exceed it.
            ulong maxKeepAliveInterval = maxSubscriptionLifetime / 3;
            if (keepAliveInterval > maxKeepAliveInterval)
            {
                keepAliveCount = Math.Max(1u, (uint)(maxKeepAliveInterval / publishingInterval));
                keepAliveInterval = keepAliveCount * publishingInterval;
            }

            // the time between publishes cannot exceed the max publishing interval.
            if (keepAliveInterval > m_maxPublishingInterval)
            {
                keepAliveCount = (uint)(m_maxPublishingInterval / publishingInterval);

                if (keepAliveCount < uint.MaxValue &&
                    m_maxPublishingInterval % publishingInterval != 0)
                {
                    keepAliveCount++;
                }
            }

            return keepAliveCount;
        }

        /// <summary>
        /// Revises the lifetime count.
        /// </summary>
        public uint ReviseLifetimeCount(
            double publishingInterval,
            uint keepAliveCount,
            uint lifetimeCount,
            bool isDurableSubscription)
        {
            ulong maxSubscriptionLifetime = GetMaximumLifetimeMilliseconds(isDurableSubscription);

            double lifetimeInterval = lifetimeCount * publishingInterval;

            // lifetime cannot be longer than the max subscription lifetime: round down
            // so that the revised lifetime does not overshoot it.
            if (lifetimeInterval > maxSubscriptionLifetime)
            {
                lifetimeCount = Math.Max(1u, (uint)(maxSubscriptionLifetime / publishingInterval));
            }

            // the lifetime must be greater than the keepalive.
            if (keepAliveCount < uint.MaxValue / 3)
            {
                if (keepAliveCount * 3 > lifetimeCount)
                {
                    lifetimeCount = keepAliveCount * 3;
                }

                lifetimeInterval = lifetimeCount * publishingInterval;
            }
            else
            {
                lifetimeCount = uint.MaxValue;
                lifetimeInterval = double.MaxValue;
            }

            // apply the minimum.
            if (m_minSubscriptionLifetime > publishingInterval &&
                m_minSubscriptionLifetime > lifetimeInterval)
            {
                lifetimeCount = (uint)(m_minSubscriptionLifetime / publishingInterval);

                if (lifetimeCount < uint.MaxValue &&
                    m_minSubscriptionLifetime % publishingInterval != 0)
                {
                    lifetimeCount++;
                }
            }

            return lifetimeCount;
        }

        /// <summary>
        /// Revises the maximum number of notifications per publish.
        /// </summary>
        public uint ReviseMaxNotificationsPerPublish(uint maxNotificationsPerPublish)
        {
            if (maxNotificationsPerPublish == 0)
            {
                return m_maxNotificationsPerPublish;
            }

            if (m_maxNotificationsPerPublish == 0 ||
                maxNotificationsPerPublish <= m_maxNotificationsPerPublish)
            {
                return maxNotificationsPerPublish;
            }

            return m_maxNotificationsPerPublish;
        }

        /// <summary>
        /// Revises the lifetime, in hours, of a durable subscription.
        /// </summary>
        public uint ReviseDurableLifetimeInHours(uint lifetimeInHours)
        {
            return lifetimeInHours == 0 || lifetimeInHours > m_maxDurableSubscriptionLifetimeInHours
                ? m_maxDurableSubscriptionLifetimeInHours
                : lifetimeInHours;
        }

        /// <summary>
        /// Returns the configured ordinary or durable subscription lifetime limit in milliseconds.
        /// </summary>
        private ulong GetMaximumLifetimeMilliseconds(bool isDurableSubscription)
        {
            return isDurableSubscription
                ? (ulong)m_maxDurableSubscriptionLifetimeInHours * 3_600_000
                : m_maxSubscriptionLifetime;
        }

        private readonly double m_minPublishingInterval;
        private readonly double m_maxPublishingInterval;
        private readonly int m_publishingResolution;
        private readonly uint m_maxSubscriptionLifetime;
        private readonly uint m_maxDurableSubscriptionLifetimeInHours;
        private readonly uint m_minSubscriptionLifetime;
        private readonly uint m_maxNotificationsPerPublish;
    }
}
