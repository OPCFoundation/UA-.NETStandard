// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Counts the <see cref="IConfigurationNodeManager.DefaultPermissionsChanged"/>
    /// notifications of one configuration node manager.
    /// </summary>
    /// <remarks>
    /// Monitored nodes and sampling groups fold <see cref="Value"/> into the stamps of their
    /// cached permission verdicts instead of subscribing to the event each. One subscription
    /// per configuration node manager keeps adding and removing a monitored item O(1): a
    /// per-node subscription rebuilds the multicast invocation list, an array as long as all
    /// monitored nodes of the server, on every first add and last remove.
    /// </remarks>
    internal sealed class DefaultPermissionsVersion
    {
        private DefaultPermissionsVersion(IConfigurationNodeManager owner)
        {
            Owner = owner;
            // every counter starts in its own range, so a verdict stamped with the counter of
            // a replaced configuration node manager never matches the counter of the new one.
            m_value = Interlocked.Add(ref s_nextBase, 1L << 32);
        }

        /// <summary>
        /// The configuration node manager whose notifications are counted.
        /// </summary>
        public IConfigurationNodeManager Owner { get; }

        /// <summary>
        /// Moves on every notification. A value read before a verdict was computed that still
        /// matches afterwards means no notification was raised in between.
        /// </summary>
        /// <remarks>
        /// Every monitored item reads this for every notification and event, on every core.
        /// Interlocked.Read is a locked compare-exchange that takes the shared cache line
        /// exclusive, so the value is read plainly where a 64-bit read is atomic.
        /// </remarks>
        public long Value => IntPtr.Size == 8
            ? Volatile.Read(ref m_value)
            : Interlocked.Read(ref m_value);

        /// <summary>
        /// Returns the counter of the server's current configuration node manager, reusing
        /// <paramref name="cached"/> while it still belongs to it.
        /// </summary>
        /// <returns><c>null</c> when the server has no configuration node manager.</returns>
        public static DefaultPermissionsVersion? Get(
            IServerInternal server,
            ref DefaultPermissionsVersion? cached)
        {
            IConfigurationNodeManager? owner = server.TryGetConfigurationNodeManager();
            if (owner == null)
            {
                return null;
            }
            DefaultPermissionsVersion? current = Volatile.Read(ref cached);
            if (current == null || !ReferenceEquals(current.Owner, owner))
            {
                current = s_versions.GetValue(owner, static value => new DefaultPermissionsVersion(value));
                current.EnsureSubscribed();
                Volatile.Write(ref cached, current);
            }
            return current;
        }

        /// <summary>
        /// Subscribes once and returns only after the handler is attached, so no caller can
        /// stamp a verdict with <see cref="Value"/> while a notification could still be missed.
        /// The factory of <see cref="ConditionalWeakTable{TKey, TValue}"/> may run more than once
        /// under a race, so only the published instance subscribes.
        /// </summary>
        private void EnsureSubscribed()
        {
            if (Volatile.Read(ref m_subscribed))
            {
                return;
            }
            lock (m_subscribeLock)
            {
                if (!m_subscribed)
                {
                    Owner.DefaultPermissionsChanged += OnDefaultPermissionsChanged;
                    Volatile.Write(ref m_subscribed, true);
                }
            }
        }

        private void OnDefaultPermissionsChanged(object? sender, EventArgs e)
        {
            Interlocked.Increment(ref m_value);
        }

        private static readonly ConditionalWeakTable<IConfigurationNodeManager, DefaultPermissionsVersion>
            s_versions = new();
        private static long s_nextBase;
        private readonly Lock m_subscribeLock = new();
        private long m_value;
        private bool m_subscribed;
    }
}
