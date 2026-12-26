// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Opc.Ua
{
    public abstract partial class NodeState
    {
        /// <summary>
        /// Whether a virtual method of a node is overridden. Where that cannot be determined, the
        /// method counts as overridden, so that no override is skipped.
        /// </summary>
        /// <param name="method">A delegate for the virtual method of the node.</param>
        private static bool IsOverridden(Delegate method)
        {
            try
            {
                return method.Method.DeclaringType != typeof(NodeState);
            }
            catch (NotSupportedException)
            {
                return true;
            }
        }

        /// <summary>
        /// Whether the current thread has enough stack left for another nested operation.
        /// </summary>
        private static bool HasSufficientStack()
        {
#if NETSTANDARD2_1_OR_GREATER || NET
            return RuntimeHelpers.TryEnsureSufficientExecutionStack();
#else
            try
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                return true;
            }
            catch (InsufficientExecutionStackException)
            {
                return false;
            }
#endif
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
                if (walk.m_visited?.Count > kMaxCachedNodes)
                {
                    walk.m_visited = null;
                }
                walk.m_visited?.Clear();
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
            /// Adds the targets of the forward notifiers of a node, so that the first target is
            /// visited next.
            /// </summary>
            public void PushNotifierTargets(NodeState node)
            {
                // Fast path: if m_notifiersLock has never been published, no AddNotifier
                // has ever run on this node, so m_notifiers must be null.  The Volatile
                // read pairs with the full-barrier CAS in GetOrCreateNotifiersLock(), which
                // is always called before any write to m_notifiers, so the observation is
                // race-free.
                Lock? nl = Volatile.Read(ref node.m_notifiersLock);
                if (nl == null)
                {
                    return;
                }
                lock (nl)
                {
                    for (int ii = (node.m_notifiers?.Count ?? 0) - 1; ii >= 0; ii--)
                    {
                        Notifier notifier = node.m_notifiers![ii];
                        if (!notifier.IsInverse && notifier.Node != null)
                        {
                            m_pending.Add((notifier.Node, false));
                        }
                    }
                }
            }

            /// <summary>
            /// Marks a node as visited. Needed where a node can be reached more than once: as a
            /// child and through notifiers, which may also form a cycle.
            /// </summary>
            /// <returns>False when the walk already visited the node.</returns>
            public bool MarkVisited(NodeState node)
            {
                m_visited ??= new HashSet<NodeState>(new NodeIdentityComparer());
                return m_visited.Add(node);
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
            private HashSet<NodeState>? m_visited;
        }

        /// <summary>
        /// A condition refresh of a node and its descendants.
        /// </summary>
        /// <remarks>
        /// <see cref="ConditionRefresh"/> is virtual. The walk calls an override, whose call of the
        /// base implementation refreshes the descendants of that node before it returns, so only
        /// nested overrides use the stack. Those nested refreshes share the set of visited nodes.
        /// </remarks>
        private sealed class ConditionRefreshWalk
        {
            private ConditionRefreshWalk(List<IFilterTarget> events)
            {
                m_events = events;
            }

            /// <summary>
            /// Refreshes the descendants of a node and the targets of its notifiers.
            /// </summary>
            public static void RefreshDescendants(
                ISystemContext context,
                NodeState node,
                List<IFilterTarget> events)
            {
                ConditionRefreshWalk? outer = t_current;
                if (outer != null &&
                    ReferenceEquals(outer.m_override, node) &&
                    ReferenceEquals(outer.m_events, events))
                {
                    // the base call of the override the outer walk is calling.
                    outer.m_override = null;
                    outer.VisitDescendants(context, node);
                    return;
                }

                var refresh = new ConditionRefreshWalk(events);
                refresh.m_visited.Add(node);
                t_current = refresh;
                try
                {
                    refresh.VisitDescendants(context, node);
                }
                finally
                {
                    t_current = outer;
                }
            }

            private void VisitDescendants(ISystemContext context, NodeState root)
            {
                SubtreeWalk walk = SubtreeWalk.Rent();
                try
                {
                    // the notifiers are read after the children were refreshed: a handler of a
                    // child may change them.
                    if (!walk.PushChildren(context, root, revisit: true))
                    {
                        walk.PushNotifierTargets(root);
                    }
                    while (walk.TryPop(out NodeState node, out bool childrenVisited))
                    {
                        if (!childrenVisited)
                        {
                            if (!m_visited.Add(node))
                            {
                                continue;
                            }
                            if (IsOverridden((Action<ISystemContext, List<IFilterTarget>, bool>)node.ConditionRefresh))
                            {
                                CallOverride(context, node);
                                continue;
                            }
                            node.OnConditionRefresh?.Invoke(context, node, m_events);
                            if (walk.PushChildren(context, node, revisit: true))
                            {
                                continue;
                            }
                        }
                        walk.PushNotifierTargets(node);
                    }
                }
                finally
                {
                    SubtreeWalk.Return(walk);
                }
            }

            private void CallOverride(ISystemContext context, NodeState node)
            {
                m_override = node;
                try
                {
                    node.ConditionRefresh(context, m_events, true);
                }
                finally
                {
                    m_override = null;
                }
            }

            [ThreadStatic]
            private static ConditionRefreshWalk? t_current;

            private readonly List<IFilterTarget> m_events;
            private readonly HashSet<NodeState> m_visited = new(new NodeIdentityComparer());

            /// <summary>The node whose override is being called, until it calls the base.</summary>
            private NodeState? m_override;
        }
    }
}
