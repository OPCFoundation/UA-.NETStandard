// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua
{
    public abstract partial class NodeState
    {
        /// <summary>
        /// Adds the children of a node, and optionally the targets of its forward notifiers,
        /// to a walk which visits the children first.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="node">The node whose descendants are visited next.</param>
        /// <param name="walk">The walk.</param>
        /// <param name="targets">
        /// The notifier targets the walk already reached. A target is visited once, so a cycle
        /// of notifiers ends the walk.
        /// </param>
        private static void PushChildrenAndNotifierTargets(
            ISystemContext context,
            NodeState node,
            SubtreeWalk walk,
            ref HashSet<NodeState>? targets)
        {
            // Fast path: if m_notifiersLock has never been published, no AddNotifier
            // has ever run on this node, so m_notifiers must be null.  The Volatile
            // read pairs with the full-barrier CAS in GetOrCreateNotifiersLock(), which
            // is always called before any write to m_notifiers, so the observation is
            // race-free.
            Lock? nl = Volatile.Read(ref node.m_notifiersLock);
            if (nl != null)
            {
                lock (nl)
                {
                    for (int ii = (node.m_notifiers?.Count ?? 0) - 1; ii >= 0; ii--)
                    {
                        Notifier notifier = node.m_notifiers![ii];
                        if (!notifier.IsInverse && notifier.Node != null)
                        {
                            targets ??= new HashSet<NodeState>(new NodeIdentityComparer());
                            if (targets.Add(notifier.Node))
                            {
                                walk.Push(notifier.Node);
                            }
                        }
                    }
                }
            }

            walk.PushChildren(context, node, revisit: false);
        }

        /// <summary>
        /// The nodes one operation on a node and its descendants still has to visit.
        /// </summary>
        /// <remarks>
        /// The pending nodes are kept on the heap, so the depth of the tree is not limited by
        /// the size of the thread's stack. The next node to visit is the last one added.
        /// </remarks>
        private sealed class SubtreeWalk
        {
            /// <summary>
            /// Takes the thread's walk, or a new one when it is in use by an outer
            /// (nested) operation on this thread. The caller owns it until it returns it.
            /// </summary>
            public static SubtreeWalk Rent()
            {
                SubtreeWalk? walk = t_cached;
                if (walk == null)
                {
                    return new SubtreeWalk();
                }
                t_cached = null;
                return walk;
            }

            /// <summary>
            /// Clears a walk taken by <see cref="Rent"/> and keeps it for the current thread,
            /// unless it grew too large. The thread may differ from the renting one.
            /// </summary>
            public static void Return(SubtreeWalk walk)
            {
                if (walk.m_children.Capacity > kMaxCachedNodes || walk.m_pending.Capacity > kMaxCachedNodes)
                {
                    return;
                }
                walk.m_children.Clear();
                walk.m_pending.Clear();
                t_cached = walk;
            }

            /// <summary>
            /// Adds one node.
            /// </summary>
            public void Push(NodeState node)
            {
                m_pending.Add((node, false));
            }

            /// <summary>
            /// Adds the children of a node, so that the first child is visited next.
            /// </summary>
            /// <param name="context">The system context.</param>
            /// <param name="node">The node whose children are added.</param>
            /// <param name="revisit">
            /// Whether to visit the node again after its descendants. Ignored when there are none.
            /// </param>
            /// <returns>Whether the node has children.</returns>
            public bool PushChildren(ISystemContext context, NodeState node, bool revisit)
            {
                m_children.Clear();
                node.GetChildren(context, m_children);
                return PushChildren(node, m_children, revisit);
            }

            /// <summary>
            /// Adds the listed children of a node, so that the first child is visited next.
            /// </summary>
            public bool PushChildren(NodeState node, List<BaseInstanceState> children, bool revisit)
            {
                if (children.Count == 0)
                {
                    return false;
                }
                if (revisit)
                {
                    m_pending.Add((node, true));
                }
                for (int ii = children.Count - 1; ii >= 0; ii--)
                {
                    m_pending.Add((children[ii], false));
                }
                return true;
            }

            /// <summary>
            /// Takes the next node.
            /// </summary>
            /// <param name="node">The node to visit.</param>
            /// <param name="childrenVisited">
            /// Whether this is the second visit of the node, after its descendants.
            /// </param>
            /// <returns>False when every node was visited.</returns>
            public bool TryPop(out NodeState node, out bool childrenVisited)
            {
                int last = m_pending.Count - 1;
                if (last < 0)
                {
                    node = null!;
                    childrenVisited = false;
                    return false;
                }
                (node, childrenVisited) = m_pending[last];
                m_pending.RemoveAt(last);
                return true;
            }

            /// <summary>
            /// Largest list kept for reuse, so a thread does not hold on to a large array.
            /// </summary>
            private const int kMaxCachedNodes = 64;

            /// <summary>
            /// One walk per thread: change masks are cleared for every written node.
            /// </summary>
            [ThreadStatic]
            private static SubtreeWalk? t_cached;

            private readonly List<BaseInstanceState> m_children = [];
            private readonly List<(NodeState Node, bool ChildrenVisited)> m_pending = [];
        }

        /// <summary>
        /// A condition refresh of a node and its descendants.
        /// </summary>
        /// <remarks>
        /// <see cref="ConditionRefresh"/> is virtual, so the walk calls it for every node and the
        /// base implementation only adds the descendants of the node being visited to the walk.
        /// </remarks>
        private sealed class ConditionRefreshWalk
        {
            public ConditionRefreshWalk(List<IFilterTarget> events)
            {
                m_events = events;
            }

            /// <summary>
            /// Refreshes the descendants of a node.
            /// </summary>
            public static void RefreshDescendants(
                ISystemContext context,
                NodeState node,
                List<IFilterTarget> events)
            {
                ConditionRefreshWalk? outer = t_current;
                if (outer != null &&
                    ReferenceEquals(outer.m_visited, node) &&
                    ReferenceEquals(outer.m_events, events))
                {
                    outer.m_visited = null;
                    PushChildrenAndNotifierTargets(context, node, outer.m_walk, ref outer.m_targets);
                    return;
                }

                var refresh = new ConditionRefreshWalk(events);
                t_current = refresh;
                try
                {
                    PushChildrenAndNotifierTargets(context, node, refresh.m_walk, ref refresh.m_targets);
                    while (refresh.m_walk.TryPop(out NodeState next, out _))
                    {
                        refresh.m_visited = next;
                        next.ConditionRefresh(context, events, true);
                    }
                }
                finally
                {
                    t_current = outer;
                }
            }

            [ThreadStatic]
            private static ConditionRefreshWalk? t_current;

            private readonly List<IFilterTarget> m_events;
            private readonly SubtreeWalk m_walk = new();
            private HashSet<NodeState>? m_targets;

            /// <summary>The node being visited, until its descendants were added to the walk.</summary>
            private NodeState? m_visited;
        }
    }
}
