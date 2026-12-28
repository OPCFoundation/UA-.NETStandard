// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The triggering links between the monitored items of one subscription
    /// (OPC 10000-4 §5.13.1.6).
    /// </summary>
    /// <remarks>
    /// Has no lock of its own: the subscription calls every member under its lock. The number
    /// of links to each triggered item is tracked, so deleting an item that is not the target
    /// of a link does not search the link lists.
    /// </remarks>
    internal sealed class TriggeringLinkTable
    {
        /// <summary>
        /// The most triggering links a subscription keeps (OPC 10000-4 §5.13.1.6).
        /// </summary>
        /// <remarks>
        /// Links are pairs of items of one subscription, so without a limit their number
        /// grows with the square of the item count. Every link costs memory and is visited
        /// under the subscription lock when the items it connects are deleted, which the
        /// publish sweep waits for. A link that would exceed the limit is refused with
        /// <see cref="StatusCodes.BadTooManyOperations"/>.
        /// </remarks>
        internal const int kMaxLinks = 256 * 1024;

        /// <summary>
        /// The number of links.
        /// </summary>
        public int Count { get; private set; }

        /// <summary>
        /// Whether no item triggers another one.
        /// </summary>
        public bool IsEmpty => m_targets.Count == 0;

        /// <summary>
        /// Returns the items linked to a triggering item.
        /// </summary>
        public bool TryGetTargets(
            uint triggeringItemId,
            [NotNullWhen(true)] out List<ITriggeredMonitoredItem>? targets)
        {
            return m_targets.TryGetValue(triggeringItemId, out targets);
        }

        /// <summary>
        /// Begins to change the links of a triggering item. The caller removes links first,
        /// adds links then and calls <see cref="LinkEdit.Complete"/>.
        /// </summary>
        public LinkEdit Edit(uint triggeringItemId)
        {
            return new LinkEdit(this, triggeringItemId);
        }

        /// <summary>
        /// Forgets all links.
        /// </summary>
        public void Clear()
        {
            m_targets.Clear();
            m_linksToTarget.Clear();
            Count = 0;
        }

        /// <summary>
        /// Removes the links of a monitored item that is deleted. A deleted item that is
        /// the target of links is collected in <paramref name="deletedTargets"/>; the links
        /// to them are removed together by <see cref="RemoveTargets"/>.
        /// </summary>
        public void RemoveItem(uint monitoredItemId, ref HashSet<uint>? deletedTargets)
        {
            if (Count == 0)
            {
                return;
            }

            if (m_targets.TryGetValue(monitoredItemId, out List<ITriggeredMonitoredItem>? triggeredItems))
            {
                m_targets.Remove(monitoredItemId);
                foreach (ITriggeredMonitoredItem triggeredItem in triggeredItems)
                {
                    ForgetLinkTo(triggeredItem.Id);
                }
            }

            if (m_linksToTarget.ContainsKey(monitoredItemId))
            {
                (deletedTargets ??= []).Add(monitoredItemId);
            }
        }

        /// <summary>
        /// Removes the links to deleted items from every link list in one pass, so a
        /// delete costs the number of links once instead of once per deleted item.
        /// </summary>
        public void RemoveTargets(HashSet<uint>? deletedTargets)
        {
            if (deletedTargets == null)
            {
                return;
            }

            List<uint>? emptyLists = null;
            foreach (KeyValuePair<uint, List<ITriggeredMonitoredItem>> link in m_targets)
            {
                List<ITriggeredMonitoredItem> triggeredItems = link.Value;
                int kept = 0;
                for (int ii = 0; ii < triggeredItems.Count; ii++)
                {
                    ITriggeredMonitoredItem triggeredItem = triggeredItems[ii];
                    uint id = triggeredItem.Id;
                    if (deletedTargets.Contains(id))
                    {
                        ForgetLinkTo(id);
                        continue;
                    }
                    triggeredItems[kept++] = triggeredItem;
                }
                if (kept == triggeredItems.Count)
                {
                    continue;
                }
                triggeredItems.RemoveRange(kept, triggeredItems.Count - kept);
                if (kept == 0)
                {
                    (emptyLists ??= []).Add(link.Key);
                }
            }

            if (emptyLists != null)
            {
                foreach (uint triggeringItemId in emptyLists)
                {
                    m_targets.Remove(triggeringItemId);
                }
            }
        }

        /// <summary>
        /// Returns the ids of the linked items by triggering item, or <c>null</c> without links.
        /// </summary>
        public Dictionary<uint, IReadOnlyList<uint>>? ToStorable()
        {
            Dictionary<uint, IReadOnlyList<uint>>? links = null;
            foreach (KeyValuePair<uint, List<ITriggeredMonitoredItem>> link in m_targets)
            {
                if (link.Value.Count == 0)
                {
                    continue;
                }

                links ??= [];
                links[link.Key] = [.. link.Value.Select(item => item.Id)];
            }
            return links;
        }

        /// <summary>
        /// Counts a link to a triggered item.
        /// </summary>
        private void CountLinkTo(uint triggeredItemId)
        {
            Count++;
            m_linksToTarget.TryGetValue(triggeredItemId, out int links);
            m_linksToTarget[triggeredItemId] = links + 1;
        }

        /// <summary>
        /// Forgets a link to a triggered item.
        /// </summary>
        private void ForgetLinkTo(uint triggeredItemId)
        {
            Count--;
            if (m_linksToTarget.TryGetValue(triggeredItemId, out int links))
            {
                if (links <= 1)
                {
                    m_linksToTarget.Remove(triggeredItemId);
                }
                else
                {
                    m_linksToTarget[triggeredItemId] = links - 1;
                }
            }
        }

        private readonly Dictionary<uint, List<ITriggeredMonitoredItem>> m_targets = [];
        private readonly Dictionary<uint, int> m_linksToTarget = [];

        /// <summary>
        /// A change of the links of one triggering item.
        /// </summary>
        internal sealed class LinkEdit
        {
            /// <summary>
            /// Begins the change.
            /// </summary>
            public LinkEdit(TriggeringLinkTable table, uint triggeringItemId)
            {
                m_table = table;
                m_triggeringItemId = triggeringItemId;
                if (!table.m_targets.TryGetValue(triggeringItemId, out List<ITriggeredMonitoredItem>? targets))
                {
                    table.m_targets[triggeringItemId] = targets = [];
                }
                m_targets = targets;

                // the lookups below cost one hash probe each instead of a scan of the list.
                m_linkedIds = [];
                foreach (ITriggeredMonitoredItem linkedItem in targets)
                {
                    m_linkedIds.Add(linkedItem.Id);
                }
            }

            /// <summary>
            /// Removes a link; must not be called after <see cref="TryAdd"/>.
            /// </summary>
            /// <returns><c>false</c> when there is no such link.</returns>
            public bool Remove(uint triggeredItemId)
            {
                if (!m_linkedIds.Remove(triggeredItemId))
                {
                    return false;
                }
                (m_removedIds ??= []).Add(triggeredItemId);
                m_table.ForgetLinkTo(triggeredItemId);
                return true;
            }

            /// <summary>
            /// Adds a link unless it exists.
            /// </summary>
            /// <returns><c>false</c> when the subscription has too many links.</returns>
            public bool TryAdd(ITriggeredMonitoredItem triggeredItem)
            {
                ApplyRemovals();

                if (m_linkedIds.Contains(triggeredItem.Id))
                {
                    return true;
                }
                if (m_table.Count >= kMaxLinks)
                {
                    return false;
                }

                m_linkedIds.Add(triggeredItem.Id);
                m_targets.Add(triggeredItem);
                m_table.CountLinkTo(triggeredItem.Id);
                return true;
            }

            /// <summary>
            /// Ends the change.
            /// </summary>
            /// <returns>
            /// <c>true</c> when the triggering item had no links before and has some now.
            /// </returns>
            public bool Complete()
            {
                ApplyRemovals();

                if (m_targets.Count == 0)
                {
                    m_table.m_targets.Remove(m_triggeringItemId);
                    return false;
                }
                return !m_hadLinks;
            }

            /// <summary>
            /// Takes the removed links out of the list once, before the first link is added.
            /// </summary>
            private void ApplyRemovals()
            {
                if (m_removalsApplied)
                {
                    return;
                }
                m_removalsApplied = true;

                if (m_removedIds != null)
                {
                    m_targets.RemoveAll(item => m_removedIds.Contains(item.Id));
                }
                m_hadLinks = m_targets.Count > 0;
            }

            private readonly TriggeringLinkTable m_table;
            private readonly uint m_triggeringItemId;
            private readonly List<ITriggeredMonitoredItem> m_targets;
            private readonly HashSet<uint> m_linkedIds;
            private HashSet<uint>? m_removedIds;
            private bool m_removalsApplied;
            private bool m_hadLinks;
        }
    }
}
