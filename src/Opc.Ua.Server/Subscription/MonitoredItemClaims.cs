// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The claims of one subscription on its monitored items, which tell the generation of a
    /// node manager that the subscription still uses an item of it.
    /// </summary>
    /// <remarks>
    /// An item that manages its own generation binding records the claim itself; the claims
    /// on other items are kept here. Has no lock of its own: the subscription calls every
    /// member under its lock. Claiming and releasing takes the lock of the monitored item.
    /// </remarks>
    internal sealed class MonitoredItemClaims
    {
        /// <summary>
        /// Creates the claims of a subscription.
        /// </summary>
        /// <param name="server">The server that owns the node manager generations.</param>
        /// <param name="subscription">The subscription the claims name as the owner.</param>
        public MonitoredItemClaims(IServerInternal server, ISubscription subscription)
        {
            m_server = server;
            m_subscription = subscription;
        }

        /// <summary>
        /// Claims an item that was added to the subscription.
        /// </summary>
        public void Claim(IMonitoredItem monitoredItem)
        {
            if (MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                binding.BindSubscription(m_subscription);
                return;
            }

            NodeManagerGeneration? generation = monitoredItem.NodeManager is { } nodeManager
                ? NodeManagerGenerationRegistry.Of(m_server).GetOrCreate(nodeManager)
                : null;
            m_foreignItemGenerations ??= new Dictionary<IMonitoredItem, NodeManagerGeneration?>(
                MonitoredItemReferenceComparer.Instance);
            m_foreignItemGenerations.Add(monitoredItem, generation);
            if (generation is not null)
            {
                generation.MonitoredItems[monitoredItem] = m_subscription;
            }
        }

        /// <summary>
        /// Removes the claim without changing the callback needed during manager cleanup.
        /// </summary>
        /// <param name="monitoredItem">The item leaving the subscription.</param>
        /// <exception cref="InvalidOperationException">The item was not claimed.</exception>
        public void Release(IMonitoredItem monitoredItem)
        {
            if (MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                binding.UnbindSubscription(m_subscription);
                return;
            }

            if (m_foreignItemGenerations?.TryGetValue(
                monitoredItem, out NodeManagerGeneration? generation) != true)
            {
                throw new InvalidOperationException("The monitored item's subscription claim is unavailable.");
            }
            generation?.MonitoredItems.TryRemove(monitoredItem, out _);
            m_foreignItemGenerations.Remove(monitoredItem);
            if (m_foreignItemGenerations.Count == 0)
            {
                m_foreignItemGenerations = null;
            }
        }

        private readonly IServerInternal m_server;
        private readonly ISubscription m_subscription;

        /// <summary>Exact generation claims for items that do not manage their own generation binding.</summary>
        private Dictionary<IMonitoredItem, NodeManagerGeneration?>? m_foreignItemGenerations;
    }
}
