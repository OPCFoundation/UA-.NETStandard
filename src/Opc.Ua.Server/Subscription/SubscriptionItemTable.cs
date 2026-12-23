// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The monitored items of one subscription and the list each of them is in: the check
    /// list, or the publish list once the item has something to report.
    /// </summary>
    /// <remarks>
    /// The subscription calls every member under its lock, except <see cref="OnItemReady"/>
    /// and <see cref="OnReadinessInvalidated"/>, which a monitored item calls under its own
    /// lock without the subscription lock. Those two only touch the ready intake, whose lock
    /// is a leaf: nothing is called while it is held. The order is subscription lock,
    /// monitored item lock, intake lock.
    /// </remarks>
    internal sealed class SubscriptionItemTable
    {
        /// <summary>
        /// Creates an empty table.
        /// </summary>
        /// <param name="claims">Claims the items for the subscription.</param>
        public SubscriptionItemTable(MonitoredItemClaims claims)
        {
            m_claims = claims;
        }

        /// <summary>
        /// The triggering links between the items.
        /// </summary>
        public TriggeringLinkTable Links { get; } = new();

        /// <summary>
        /// The number of items.
        /// </summary>
        public int Count => m_monitoredItems.Count;

        /// <summary>
        /// The number of items without anything to report.
        /// </summary>
        public int ToCheckCount => m_itemsToCheck.Count;

        /// <summary>
        /// The number of items with something to report.
        /// </summary>
        public int ToPublishCount => m_itemsToPublish.Count;

        /// <summary>
        /// The first item to publish; <see cref="MoveToCheckList"/> takes it off the list.
        /// </summary>
        public LinkedListNode<IMonitoredItem>? FirstToPublish => m_itemsToPublish.First;

        /// <summary>
        /// The items; enumerate them under the subscription lock.
        /// </summary>
        public IEnumerable<IMonitoredItem> Items => m_monitoredItems.Values.Select(node => node.Value);

        /// <summary>
        /// Returns a copy of the items for use outside of the subscription lock.
        /// </summary>
        public List<IMonitoredItem> ToList()
        {
            return [.. Items];
        }

        /// <summary>
        /// Whether the subscription has an item.
        /// </summary>
        public bool Contains(uint monitoredItemId)
        {
            return m_monitoredItems.ContainsKey(monitoredItemId);
        }

        /// <summary>
        /// Looks up an item.
        /// </summary>
        public bool TryGet(uint monitoredItemId, [NotNullWhen(true)] out IMonitoredItem? monitoredItem)
        {
            if (m_monitoredItems.TryGetValue(monitoredItemId, out LinkedListNode<IMonitoredItem>? node))
            {
                monitoredItem = node.Value;
                return true;
            }
            monitoredItem = null;
            return false;
        }

        /// <summary>
        /// Adds an item to the check list and claims it for the subscription.
        /// </summary>
        public void Add(IMonitoredItem monitoredItem)
        {
            LinkedListNode<IMonitoredItem> node = m_itemsToCheck.AddLast(monitoredItem);
            m_monitoredItems.Add(monitoredItem.Id, node);
            m_claims.Claim(monitoredItem);

            if (monitoredItem.IsReadySignaling)
            {
                m_signalingItemCount++;

                // a value queued before the item was attached to the subscription was not
                // signalled to it.
                MarkReadyCandidate(monitoredItem);
            }
        }

        /// <summary>
        /// Adds an item that is neither published nor claimed, because its lifetime remains
        /// with its caller.
        /// </summary>
        public void AddExternal(IMonitoredItem monitoredItem)
        {
            m_monitoredItems.Add(monitoredItem.Id, new LinkedListNode<IMonitoredItem>(monitoredItem));
        }

        /// <summary>
        /// Removes an item added by <see cref="AddExternal"/> unless it was replaced.
        /// </summary>
        public void RemoveExternal(IMonitoredItem monitoredItem)
        {
            if (m_monitoredItems.TryGetValue(
                    monitoredItem.Id,
                    out LinkedListNode<IMonitoredItem>? node) &&
                ReferenceEquals(node.Value, monitoredItem))
            {
                m_monitoredItems.Remove(monitoredItem.Id);
            }
        }

        /// <summary>
        /// Removes an item and releases the claim on it. The caller calls
        /// <see cref="CompleteRemoval"/> once after it removed the items of a request.
        /// </summary>
        /// <param name="monitoredItemId">The id of the item.</param>
        /// <param name="deletedTargets">Collects the removed items other items trigger.</param>
        /// <param name="monitoredItem">The removed item.</param>
        /// <returns><c>false</c> when the subscription has no such item.</returns>
        public bool Remove(
            uint monitoredItemId,
            ref HashSet<uint>? deletedTargets,
            [NotNullWhen(true)] out IMonitoredItem? monitoredItem)
        {
            if (!m_monitoredItems.TryGetValue(
                monitoredItemId,
                out LinkedListNode<IMonitoredItem>? node))
            {
                monitoredItem = null;
                return false;
            }

            monitoredItem = node.Value;
            m_monitoredItems.Remove(monitoredItemId);
            m_claims.Release(monitoredItem);
            if (monitoredItem.IsReadySignaling)
            {
                m_signalingItemCount--;
            }
            Links.RemoveItem(monitoredItemId, ref deletedTargets);
            node.List?.Remove(node);
            return true;
        }

        /// <summary>
        /// Removes the links to the items a request removed and bounds the candidates.
        /// </summary>
        /// <param name="deletedTargets">The items collected by <see cref="Remove"/>.</param>
        public void CompleteRemoval(HashSet<uint>? deletedTargets)
        {
            Links.RemoveTargets(deletedTargets);
            PurgeDeletedReadyCandidates();
        }

        /// <summary>
        /// Removes all items and releases the claims on them.
        /// </summary>
        /// <returns>The removed items, which the caller deletes or disposes.</returns>
        public List<IMonitoredItem> RemoveAll()
        {
            List<IMonitoredItem> monitoredItems = ToList();
            foreach (IMonitoredItem monitoredItem in monitoredItems)
            {
                m_claims.Release(monitoredItem);
            }
            m_monitoredItems.Clear();
            Links.Clear();
            m_itemsToCheck.Clear();
            m_itemsToPublish.Clear();
            ClearReadyCandidates();
            return monitoredItems;
        }

        /// <summary>
        /// Moves an item from the publish list back to the check list. A value queued while
        /// the item was in the publish list was not looked at by the publish timer, so the
        /// item becomes a candidate again when it has something pending.
        /// </summary>
        public void MoveToCheckList(LinkedListNode<IMonitoredItem> node)
        {
            m_itemsToPublish.Remove(node);
            m_itemsToCheck.AddLast(node);
            MarkPendingCandidate(node.Value);
        }

        /// <summary>
        /// Takes the signal of an item that has something to report. Called by the item under
        /// its own lock (see <see cref="IMonitoredItemReadySink"/>).
        /// </summary>
        public void OnItemReady(IMonitoredItem monitoredItem, uint monitoredItemId, bool readyToReport)
        {
            lock (m_readyIntakeLock)
            {
                m_readyIntake.Add(new ReadyCandidate(monitoredItem, monitoredItemId, readyToReport));
            }
        }

        /// <summary>
        /// Notes that an earlier signal of an item may no longer hold. Called by the item under
        /// its own lock (see <see cref="IMonitoredItemReadySink"/>).
        /// </summary>
        public void OnReadinessInvalidated()
        {
            Interlocked.Exchange(ref m_readinessInvalidated, 1);
        }

        /// <summary>
        /// Moves the monitored items that have data to report from the check list to the
        /// publish list, including items linked to a triggering item that has data.
        /// </summary>
        /// <remarks>
        /// The caller holds the subscription lock. Only the items that signalled pending
        /// notifications since they were last looked at are checked
        /// (<see cref="IMonitoredItem.IsReadySignaling"/>), so the cost follows the number of
        /// changed items rather than the size of the subscription. A subscription that has
        /// an item which cannot signal scans all items, as before.
        /// </remarks>
        public void PromoteReady()
        {
            // a change an item made to itself outside of a publish may have made a
            // ready-to-report signal stale. Invalidations are consumed before the intake is
            // taken, so the candidate of an item that signalled and then invalidated is in
            // this pass; a newer invalidation is also honoured now but kept for the next pass.
            bool invalidated = Interlocked.Exchange(ref m_readinessInvalidated, 0) != 0;

            TakeReadyIntake();

            // an item the subscription does not know to signal: a custom IMonitoredItem.
            if (m_monitoredItems.Count != m_signalingItemCount)
            {
                // the scan reads every item, but the candidates it leaves keep their flags
                // for when the subscription stops scanning.
                m_recheckReadyCandidates |= invalidated;
                DropPublishListCandidates();
                ScanAllMonitoredItems();
                return;
            }

            // so may a configuration change.
            bool recheck = invalidated ||
                m_recheckReadyCandidates ||
                Volatile.Read(ref m_readinessInvalidated) != 0;
            m_recheckReadyCandidates = false;

            // compacts the candidates in place; triggered items may be appended while the
            // list is walked and are checked in the same pass.
            int kept = 0;
            for (int ii = 0; ii < m_readyCandidates.Count; ii++)
            {
                ReadyCandidate candidate = m_readyCandidates[ii];
                IMonitoredItem monitoredItem = candidate.Item;

                if (!m_monitoredItems.TryGetValue(
                        candidate.Id,
                        out LinkedListNode<IMonitoredItem>? node) ||
                    !ReferenceEquals(node.Value, monitoredItem))
                {
                    // deleted.
                    monitoredItem.ReleaseReadySignal();
                    continue;
                }

                if (!ReferenceEquals(node.List, m_itemsToCheck))
                {
                    // already in the publish list, which holds the signal and checks the
                    // item again when it leaves the list.
                    continue;
                }

                // The item said it was ready to report when it signalled, and a value or the
                // passing time does not take that back: move it without reading it, so the
                // publish step is its only cold touch. The publish list keeps the signal.
                if (candidate.ReadyToReport && !recheck)
                {
                    m_itemsToCheck.Remove(node);
                    m_itemsToPublish.AddLast(node);
                    TriggerLinkedItems(monitoredItem, promoteTriggeredItems: true);
                    continue;
                }

                IMonitoredItem signaling = monitoredItem;
                bool ready = IsReadyToReport(monitoredItem);
                if (ready)
                {
                    m_itemsToCheck.Remove(node);
                    m_itemsToPublish.AddLast(node);
                }

                // update any triggered items; ready ones are appended to the publish list.
                TriggerLinkedItems(monitoredItem, promoteTriggeredItems: true);

                if (ready)
                {
                    continue;
                }

                if (signaling.HasPendingNotifications)
                {
                    m_readyCandidates[kept++] = new ReadyCandidate(monitoredItem, candidate.Id, false);
                    continue;
                }

                // a value queued after the flags were read signals again; one queued before
                // the release is seen by the second check.
                signaling.ReleaseReadySignal();
                if (signaling.HasPendingNotifications &&
                    signaling.TryAcquireReadySignal())
                {
                    m_readyCandidates[kept++] = new ReadyCandidate(monitoredItem, candidate.Id, false);
                }
            }

            m_readyCandidates.RemoveRange(kept, m_readyCandidates.Count - kept);
        }

        /// <summary>
        /// Drops the candidates whose item is in the publish list or deleted while the
        /// subscription scans all items, so the candidates stay bounded until the
        /// subscription uses them again.
        /// </summary>
        /// <remarks>
        /// The caller holds the subscription lock. The publish list releases the signal of an item
        /// when the item leaves it and adds a new candidate when something is pending, so
        /// the entries of those items are not needed.
        /// </remarks>
        private void DropPublishListCandidates()
        {
            int kept = 0;
            for (int ii = 0; ii < m_readyCandidates.Count; ii++)
            {
                ReadyCandidate candidate = m_readyCandidates[ii];
                if (!m_monitoredItems.TryGetValue(
                        candidate.Id,
                        out LinkedListNode<IMonitoredItem>? node) ||
                    !ReferenceEquals(node.Value, candidate.Item))
                {
                    candidate.Item.ReleaseReadySignal();
                    continue;
                }
                if (!ReferenceEquals(node.List, m_itemsToCheck))
                {
                    continue;
                }
                m_readyCandidates[kept++] = candidate;
            }
            m_readyCandidates.RemoveRange(kept, m_readyCandidates.Count - kept);
        }

        /// <summary>
        /// Moves the ready signals received from the monitored items to the candidates.
        /// </summary>
        /// <remarks>The caller holds the subscription lock.</remarks>
        private void TakeReadyIntake()
        {
            List<ReadyCandidate> taken;
            lock (m_readyIntakeLock)
            {
                taken = m_readyIntake;
                if (taken.Count == 0)
                {
                    return;
                }
                m_readyIntake = m_readyIntakeSpare;
            }

            m_readyCandidates.AddRange(taken);
            taken.Clear();
            m_readyIntakeSpare = taken;
        }

        /// <summary>
        /// Makes the publish timer check a monitored item at its next expiry, for changes
        /// that the item does not signal itself (created, restored, modified, monitoring
        /// mode or triggering links changed).
        /// </summary>
        /// <remarks>The caller holds the subscription lock.</remarks>
        public void MarkReadyCandidate(IMonitoredItem monitoredItem, bool configurationChanged = true)
        {
            if (!monitoredItem.IsReadySignaling)
            {
                return;
            }

            IMonitoredItem signaling = monitoredItem;

            if (signaling.TryAcquireReadySignal())
            {
                m_readyCandidates.Add(new ReadyCandidate(monitoredItem, monitoredItem.Id, false));
            }
            else if (configurationChanged)
            {
                // the candidate that holds the signal may say the item is ready to report
                // from before the change; the next pass checks every candidate.
                m_recheckReadyCandidates = true;
            }
        }

        /// <summary>
        /// Moves a monitored item that was found ready to report from the check list to the
        /// publish list, outside of a candidate that holds its ready signal.
        /// </summary>
        /// <remarks>
        /// The caller holds the subscription lock. The publish list holds the signal while the item
        /// is in it. When a candidate holds the signal instead, the candidate may say the
        /// item is ready to report although this publish takes the value, so the next pass
        /// checks every candidate.
        /// </remarks>
        private void MoveCheckedToPublishList(LinkedListNode<IMonitoredItem> node)
        {
            m_itemsToCheck.Remove(node);
            m_itemsToPublish.AddLast(node);

            if (node.Value.IsReadySignaling &&
                !node.Value.TryAcquireReadySignal())
            {
                m_recheckReadyCandidates = true;
            }
        }

        /// <summary>
        /// Releases the ready signal of a monitored item that left the publish list and
        /// marks it as a candidate when it still has something pending.
        /// </summary>
        /// <remarks>
        /// The caller holds the subscription lock. The publish list holds the signal of the items
        /// the publish timer moved to it. The item was just published, so reading it here
        /// is cheap and the candidate says whether it is ready to report.
        /// </remarks>
        private void MarkPendingCandidate(IMonitoredItem monitoredItem)
        {
            if (!monitoredItem.IsReadySignaling)
            {
                return;
            }

            IMonitoredItem signaling = monitoredItem;

            // a value queued after the release signals again; one queued before it is seen
            // by the check.
            signaling.ReleaseReadySignal();
            if (signaling.HasPendingNotifications &&
                signaling.TryAcquireReadySignal())
            {
                m_readyCandidates.Add(new ReadyCandidate(
                    monitoredItem,
                    monitoredItem.Id,
                    IsReadyToReport(monitoredItem)));
            }
        }

        /// <summary>
        /// Drops the candidates of deleted monitored items once they outnumber the live
        /// ones.
        /// </summary>
        /// <remarks>
        /// The caller holds the subscription lock. A deleted item keeps its candidate entry until
        /// the publish timer looks at it, which a subscription with publishing disabled
        /// never does, so without this a create/delete loop would retain every deleted item.
        /// A live item holds at most one entry (its ready signal), so the lists are compacted
        /// only when they hold more than twice the live items plus a slack; the cost is
        /// amortized over at least as many deletes as entries are walked.
        /// </remarks>
        private void PurgeDeletedReadyCandidates()
        {
            int intake;
            lock (m_readyIntakeLock)
            {
                intake = m_readyIntake.Count;
            }
            if (m_readyCandidates.Count + intake <= (2 * m_signalingItemCount) + kReadyCandidateSlack)
            {
                return;
            }

            TakeReadyIntake();

            int kept = 0;
            for (int ii = 0; ii < m_readyCandidates.Count; ii++)
            {
                ReadyCandidate candidate = m_readyCandidates[ii];
                if (!m_monitoredItems.TryGetValue(
                        candidate.Id,
                        out LinkedListNode<IMonitoredItem>? node) ||
                    !ReferenceEquals(node.Value, candidate.Item))
                {
                    candidate.Item.ReleaseReadySignal();
                    continue;
                }
                m_readyCandidates[kept++] = candidate;
            }
            m_readyCandidates.RemoveRange(kept, m_readyCandidates.Count - kept);
        }

        /// <summary>
        /// Forgets all candidates when the monitored items are removed together.
        /// </summary>
        /// <remarks>The caller holds the subscription lock.</remarks>
        private void ClearReadyCandidates()
        {
            lock (m_readyIntakeLock)
            {
                m_readyIntake.Clear();
            }
            m_readyCandidates.Clear();
            m_signalingItemCount = 0;
        }

        /// <summary>
        /// Checks all monitored items for data to report; used while the subscription has an
        /// item that does not signal it.
        /// </summary>
        /// <remarks>The caller holds the subscription lock.</remarks>
        private void ScanAllMonitoredItems()
        {
            // check for monitored items that are ready to publish.
            LinkedListNode<IMonitoredItem>? current = m_itemsToCheck.First;
            bool itemsTriggered = false;

            while (current != null)
            {
                LinkedListNode<IMonitoredItem>? next = current.Next;
                IMonitoredItem monitoredItem = current.Value;

                // check if the item is ready to publish.
                if (IsReadyToReport(monitoredItem))
                {
                    MoveCheckedToPublishList(current);
                }

                // update any triggered items.
                if (TriggerLinkedItems(monitoredItem, promoteTriggeredItems: false))
                {
                    itemsTriggered = true;
                }

                current = next;
            }

            // need to go through the list again if items were triggered.
            if (itemsTriggered)
            {
                current = m_itemsToCheck.First;

                while (current != null)
                {
                    LinkedListNode<IMonitoredItem>? next = current.Next;
                    IMonitoredItem monitoredItem = current.Value;

                    if (IsReadyToReport(monitoredItem))
                    {
                        MoveCheckedToPublishList(current);
                    }

                    current = next;
                }
            }
        }

        /// <summary>
        /// Returns whether a monitored item has notifications to report. A DISABLED item
        /// reports nothing and a SAMPLING item only reports when it was triggered (OPC
        /// 10000-4 §5.12.1.3, §5.13.1.6), so a pending resend (ResendData, a transfer with
        /// initial values) only counts for a REPORTING item. Applied by the pipeline so the
        /// rule holds for every <see cref="IMonitoredItem"/> implementation.
        /// </summary>
        private static bool IsReadyToReport(IMonitoredItem monitoredItem)
        {
            switch (monitoredItem.MonitoringMode)
            {
                case MonitoringMode.Reporting:
                    return monitoredItem.IsResendData || monitoredItem.IsReadyToPublish;
                case MonitoringMode.Sampling:
                    return monitoredItem.IsReadyToPublish;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Triggers the items linked to a triggering item that has queued a notification
        /// since its links were last evaluated (OPC 10000-4 §5.13.1.6).
        /// </summary>
        /// <remarks>
        /// The caller holds the subscription lock. When <paramref name="promoteTriggeredItems"/> is
        /// set, linked items that became ready are moved from the check list to the end of
        /// the publish list so the publish pass in progress reports them.
        /// </remarks>
        /// <returns><c>true</c> when at least one linked item was triggered.</returns>
        public bool TriggerLinkedItems(IMonitoredItem monitoredItem, bool promoteTriggeredItems)
        {
            if (Links.IsEmpty ||
                !monitoredItem.IsReadyToTrigger ||
                !Links.TryGetTargets(
                    monitoredItem.Id,
                    out List<ITriggeredMonitoredItem>? triggeredItems))
            {
                return false;
            }

            bool itemsTriggered = false;
            for (int ii = 0; ii < triggeredItems.Count; ii++)
            {
                if (!triggeredItems[ii].SetTriggered())
                {
                    continue;
                }

                itemsTriggered = true;

                if (promoteTriggeredItems &&
                    m_monitoredItems.TryGetValue(
                        triggeredItems[ii].Id,
                        out LinkedListNode<IMonitoredItem>? triggeredNode) &&
                    ReferenceEquals(triggeredNode.List, m_itemsToCheck))
                {
                    if (IsReadyToReport(triggeredNode.Value))
                    {
                        MoveCheckedToPublishList(triggeredNode);
                    }
                    else
                    {
                        MarkReadyCandidate(triggeredNode.Value, configurationChanged: false);
                    }
                }
            }

            // clear ReadyToTrigger flag after trigger
            monitoredItem.IsReadyToTrigger = false;
            return itemsTriggered;
        }

        /// <summary>
        /// The candidate entries of deleted items tolerated before they are purged.
        /// </summary>
        private const int kReadyCandidateSlack = 64;

        private readonly MonitoredItemClaims m_claims;
        private readonly Dictionary<uint, LinkedListNode<IMonitoredItem>> m_monitoredItems = [];
        private readonly LinkedList<IMonitoredItem> m_itemsToCheck = new();
        private readonly LinkedList<IMonitoredItem> m_itemsToPublish = new();
        private readonly Lock m_readyIntakeLock = new();
        private List<ReadyCandidate> m_readyIntake = [];
        private List<ReadyCandidate> m_readyIntakeSpare = [];
        private readonly List<ReadyCandidate> m_readyCandidates = [];
        private bool m_recheckReadyCandidates;
        private int m_readinessInvalidated;
        private int m_signalingItemCount;

        /// <summary>
        /// A monitored item that signalled it has something to report.
        /// </summary>
        /// <param name="Item">The item.</param>
        /// <param name="Id">The id of the item, read by the item when it signalled.</param>
        /// <param name="ReadyToReport">Whether the item was ready to report when it
        /// signalled.</param>
        private readonly record struct ReadyCandidate(IMonitoredItem Item, uint Id, bool ReadyToReport);
    }
}
