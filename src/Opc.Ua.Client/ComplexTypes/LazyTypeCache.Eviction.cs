// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua.Client
{
    internal sealed partial class LazyTypeCache
    {
        private void Publish(Image initial, Image candidate, ArrayOf<ExpandedNodeId> ids, CancellationToken ct)
        {
            var requested = new Dictionary<ExpandedNodeId, Registration>();
            foreach (ExpandedNodeId id in ids)
            {
                Collect(candidate, id, requested);
            }
            if (requested.Count > m_options.MaxTypesPerLoad)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                    "Too many types in the requested dependency closure.");
            }

            // Do not modify recency until the replacement factory is complete. In particular,
            // an oversized root can serve its waiter without displacing useful warm entries.
            int limit = m_options.MaxCachedTypes ?? int.MaxValue;
            long now = m_clock.GetTimestamp();
            if (ReferenceEquals(initial, m_image) && candidate.Count <= limit &&
                (m_recency.First == null || !IsExpired(m_recency.First.Value, now)))
            {
                ct.ThrowIfCancellationRequested();
                foreach (ExpandedNodeId id in ids)
                {
                    if (candidate.Aliases.TryGetValue(id, out Registration? root))
                    {
                        Touch(root.Id, now);
                    }
                }
                m_image = candidate;
                ScheduleExpiry();
                return;
            }

            var keep = new Dictionary<ExpandedNodeId, Registration>();
            var promoted = new List<ExpandedNodeId>();
            for (int i = ids.Count - 1; i >= 0; i--)
            {
                if (!candidate.Aliases.TryGetValue(ids[i], out Registration? root))
                {
                    continue;
                }
                if (requested.Count > limit && !Fits(candidate, root.Id, limit))
                {
                    continue;
                }
                if (!TryInclude(candidate, root.Id, keep, limit))
                {
                    break;
                }
                promoted.Add(root.Id);
            }

            LinkedListNode<Root>? oldest = m_recency.Last;
            while (oldest != null && !IsExpired(oldest.Value, now) &&
                TryInclude(candidate, oldest.Value.Id, keep, limit))
            {
                oldest = oldest.Previous;
            }
            Image next = keep.Count == candidate.Count ? candidate : Rebuild(keep);
            CheckGeneration();
            ct.ThrowIfCancellationRequested();
            while (oldest != null)
            {
                LinkedListNode<Root>? previous = oldest.Previous;
                Remove(oldest);
                oldest = previous;
            }
            for (int i = promoted.Count - 1; i >= 0; i--)
            {
                Touch(promoted[i], now);
            }
            m_image = next;
            ScheduleExpiry();
        }

        private static bool Fits(Image candidate, ExpandedNodeId id, int limit)
        {
            var closure = new Dictionary<ExpandedNodeId, Registration>();
            Collect(candidate, id, closure);
            return closure.Count <= limit;
        }

        private static bool TryInclude(
            Image candidate, ExpandedNodeId id, Dictionary<ExpandedNodeId, Registration> keep, int limit)
        {
            if (keep.ContainsKey(id))
            {
                return true;
            }
            if (candidate.Count <= limit)
            {
                Collect(candidate, id, keep);
                return true;
            }
            var closure = new Dictionary<ExpandedNodeId, Registration>();
            Collect(candidate, id, closure);
            int additional = 0;
            foreach (ExpandedNodeId type in closure.Keys)
            {
                if (!keep.ContainsKey(type))
                {
                    additional++;
                }
            }
            if (additional > limit - keep.Count)
            {
                return false;
            }
            foreach (KeyValuePair<ExpandedNodeId, Registration> entry in closure)
            {
                keep[entry.Key] = entry.Value;
            }
            return true;
        }

        private void Touch(ExpandedNodeId id, long timestamp)
        {
            var root = new Root(id, timestamp);
            if (m_roots.TryGetValue(id, out LinkedListNode<Root>? node))
            {
                m_recency.Remove(node);
                node.Value = root;
                m_recency.AddLast(node);
            }
            else
            {
                m_roots.Add(id, m_recency.AddLast(root));
            }
        }

        private void Remove(LinkedListNode<Root> node)
        {
            Interlocked.Increment(ref m_evictions);
            m_recency.Remove(node);
            m_roots.Remove(node.Value.Id);
        }

        private bool IsExpired(Root root, long now)
        {
            return m_options.TypeIdleTimeout is TimeSpan idle &&
                m_clock.GetElapsedTime(root.Timestamp, now) >= idle;
        }

        private void Expire()
        {
            lock (m_gate)
            {
                if (!m_retired)
                {
                    ExpireRoots();
                    ScheduleExpiry();
                }
            }
        }

        private void ExpireRoots()
        {
            long now = m_clock.GetTimestamp();
            if (m_recency.First == null || !IsExpired(m_recency.First.Value, now))
            {
                return;
            }
            while (m_recency.First != null && IsExpired(m_recency.First.Value, now))
            {
                Remove(m_recency.First);
            }
            var keep = new Dictionary<ExpandedNodeId, Registration>();
            foreach (Root root in m_recency)
            {
                Collect(m_image, root.Id, keep);
            }
            if (keep.Count != m_image.Count)
            {
                m_image = Rebuild(keep);
            }
        }

        private void ScheduleExpiry()
        {
            if (m_expiry != null && m_recency.First != null && m_options.TypeIdleTimeout is TimeSpan idle)
            {
                TimeSpan due = idle - m_clock.GetElapsedTime(m_recency.First.Value.Timestamp);
                m_expiry.Change(due < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : due,
                    Timeout.InfiniteTimeSpan);
            }
        }

        private readonly record struct Root(ExpandedNodeId Id, long Timestamp);

        private readonly Dictionary<ExpandedNodeId, LinkedListNode<Root>> m_roots = [];
        private readonly LinkedList<Root> m_recency = [];
        private readonly ITimer? m_expiry;
        private readonly EncodeableFactory m_baseline;
        private readonly Image m_empty;
        private Image m_image;
    }
}
