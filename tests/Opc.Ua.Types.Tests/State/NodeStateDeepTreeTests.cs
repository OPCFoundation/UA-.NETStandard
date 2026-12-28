// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.State
{
    /// <summary>
    /// The operations that visit a node and all its descendants work for a tree of any depth
    /// and keep the documented visiting order.
    /// </summary>
    [TestFixture]
    [Category("NodeState")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class NodeStateDeepTreeTests
    {
        private const int kDepth = 50_000;

        private readonly SystemContext m_context = new(NUnitTelemetryContext.Create())
        {
            NamespaceUris = new NamespaceTable()
        };

        [Test]
        public void EventMonitoringFlagReachesTheEndOfADeepChain()
        {
            List<BaseObjectState> chain = CreateChain();

            chain[0].SetAreEventsMonitored(m_context, true, true);
            Assert.That(chain.All(node => node.AreEventsMonitored), Is.True);

            chain[0].SetAreEventsMonitored(m_context, false, true);
            Assert.That(chain.Any(node => node.AreEventsMonitored), Is.False);
        }

        [Test]
        public void ConditionRefreshReachesTheEndOfADeepChain()
        {
            List<BaseObjectState> chain = CreateChain();
            int calls = 0;
            chain[^1].OnConditionRefresh = (_, _, _) => calls++;

            chain[0].ConditionRefresh(m_context, [], true);

            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void ClearChangeMasksReachesTheEndOfADeepChain()
        {
            List<BaseObjectState> chain = CreateChain();
            var visited = new List<NodeState>();
            chain[0].OnStateChanged = (_, node, _) => visited.Add(node);
            chain[^1].OnStateChanged = (_, node, _) => visited.Add(node);

            chain[0].ClearChangeMasks(m_context, true);

            NodeState[] expected = [chain[^1], chain[0]];
            Assert.That(visited, Is.EqualTo(expected));
        }

        [Test]
        public async Task ClearChangeMasksAsyncReachesTheEndOfADeepChainAsync()
        {
            List<BaseObjectState> chain = CreateChain();
            var visited = new List<NodeState>();
            chain[0].OnStateChanged = (_, node, _) => visited.Add(node);
            chain[^1].OnStateChanged = (_, node, _) => visited.Add(node);

            await chain[0].ClearChangeMasksAsync(m_context, true).ConfigureAwait(false);

            NodeState[] expected = [chain[^1], chain[0]];
            Assert.That(visited, Is.EqualTo(expected));
        }

        [Test]
        public void CreateLifecycleCompletesForADeepChain()
        {
            List<BaseObjectState> chain = CreateChain();

            chain[0].CreateAsPredefinedNode(m_context);

            Assert.That(chain.All(node => node.IsCreated), Is.True);
        }

        [Test]
        public void DeleteReachesTheEndOfADeepChain()
        {
            List<BaseObjectState> chain = CreateChain();
            var visited = new List<NodeState>();
            chain[0].OnStateChanged = (_, node, _) => visited.Add(node);
            chain[^1].OnStateChanged = (_, node, _) => visited.Add(node);

            chain[0].Delete(m_context);

            NodeState[] expected = [chain[^1], chain[0]];
            Assert.That(visited, Is.EqualTo(expected));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ClearChangeMasksReportsChildrenInOrderBeforeTheirParentAsync(bool asynchronously)
        {
            LifecycleObjectState root = CreateTree(out List<string> log);
            foreach (NodeState node in Descendants(root).Prepend(root))
            {
                node.OnStateChanged = (_, changed, _) => log.Add(changed.SymbolicName);
            }

            if (asynchronously)
            {
                await root.ClearChangeMasksAsync(m_context, true).ConfigureAwait(false);
            }
            else
            {
                root.ClearChangeMasks(m_context, true);
            }

            string[] expected = ["A1", "A2", "A", "B1", "B", "Root"];
            Assert.That(log, Is.EqualTo(expected));
        }

        [Test]
        public void ClearChangeMasksKeepsTheMasksOfANodeWhoseHandlerFails()
        {
            LifecycleObjectState root = CreateTree(out _);
            BaseInstanceState failing = Descendants(root).Single(node => node.SymbolicName == "B1");
            failing.OnStateChanged = (_, _, _) => throw new ServiceResultException(StatusCodes.BadUnexpectedError);

            Assert.That(() => root.ClearChangeMasks(m_context, true), Throws.TypeOf<ServiceResultException>());

            Assert.That(failing.ChangeMasks, Is.Not.EqualTo(NodeStateChangeMasks.None));
            Assert.That(root.ChangeMasks, Is.Not.EqualTo(NodeStateChangeMasks.None));
        }

        [Test]
        public void LifecycleCallbacksKeepTheirOrder()
        {
            LifecycleObjectState root = CreateTree(out List<string> log);

            root.CreateAsPredefinedNode(m_context);

            string[] expected =
            [
                "+Root", "+A", "+A1", "+A2", "+B", "+B1",
                "A1", "A2", "A", "B1", "B", "Root"
            ];
            Assert.That(log, Is.EqualTo(expected));

            log.Clear();
            root.Delete(m_context);

            string[] expectedDeletion =
            [
                "-Root", "-A", "-A1", "x-A1", "-A2", "x-A2", "x-A", "-B", "-B1", "x-B1", "x-B", "x-Root"
            ];
            Assert.That(log, Is.EqualTo(expectedDeletion));
        }

        [Test]
        public void DeleteCallsTheOverrideOfADescendant()
        {
            var root = new BaseObjectState(null) { SymbolicName = "Root" };
            var custom = new CustomDeleteObjectState(root) { SymbolicName = "Custom" };
            var leaf = new CustomDeleteObjectState(custom) { SymbolicName = "Leaf" };
            root.AddChild(custom);
            custom.AddChild(leaf);

            root.Delete(m_context);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(custom.DeleteCalls, Is.EqualTo(1));
                Assert.That(custom.LeafDeletedBeforeReturn, Is.True);
                Assert.That(leaf.DeleteCalls, Is.EqualTo(1));
            }
        }

        [Test]
        public void ConditionRefreshCallsTheOverrideOfADescendantAndKeepsTheOrder()
        {
            var calls = new List<string>();
            var root = new RefreshObjectState(null, calls) { SymbolicName = "Root" };
            var first = new RefreshObjectState(root, calls) { SymbolicName = "First" };
            var nested = new RefreshObjectState(first, calls) { SymbolicName = "Nested" };
            var hidden = new RefreshObjectState(root, calls) { SymbolicName = "Hidden", SkipBase = true };
            var unreachable = new RefreshObjectState(hidden, calls) { SymbolicName = "Unreachable" };
            root.AddChild(first);
            first.AddChild(nested);
            root.AddChild(hidden);
            hidden.AddChild(unreachable);

            root.ConditionRefresh(m_context, [], true);

            string[] expected = ["Root", "First", "Nested", "Hidden"];
            Assert.That(calls, Is.EqualTo(expected));
        }

        [Test]
        public void ConditionRefreshStartedByAHandlerCompletesBeforeItReturns()
        {
            var root = new BaseObjectState(null) { SymbolicName = "Root" };
            var other = new BaseObjectState(null) { SymbolicName = "Other" };
            var otherChild = new BaseObjectState(other) { SymbolicName = "OtherChild" };
            other.AddChild(otherChild);
            bool reached = false;
            bool reachedBeforeReturn = false;
            otherChild.OnConditionRefresh = (_, _, _) => reached = true;
            root.OnConditionRefresh = (context, _, events) =>
            {
                other.ConditionRefresh(context, events, true);
                reachedBeforeReturn = reached;
            };

            root.ConditionRefresh(m_context, [], true);

            Assert.That(reachedBeforeReturn, Is.True);
        }

        [Test]
        public async Task ClearChangeMasksAsyncReachesTheEndOfADeepChainWithExecutorsAsync()
        {
            List<BaseObjectState> chain = CreateChain();
            int active = 0;
            int activeAtTheEnd = 0;
            var executor = new NodeWriteOperationExecutor(
                operation => operation(),
                (operation, ct) => operation(ct),
                async (operation, ct) =>
                {
                    Interlocked.Increment(ref active);
                    try
                    {
                        await operation(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref active);
                    }
                });
            foreach (BaseObjectState node in chain)
            {
                node.BindWriteOperationExecutor(executor, asynchronousChangeMaskNotifications: true);
            }
            var visited = new List<NodeState>();
            chain[0].OnStateChanged = (_, node, _) => visited.Add(node);
            chain[^1].OnStateChanged = (_, node, _) =>
            {
                visited.Add(node);
                activeAtTheEnd = Volatile.Read(ref active);
            };

            await chain[0].ClearChangeMasksAsync(m_context, true).ConfigureAwait(false);

            NodeState[] expected = [chain[^1], chain[0]];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(visited, Is.EqualTo(expected));
                // every ancestor keeps its admission while its descendants are visited.
                Assert.That(activeAtTheEnd, Is.EqualTo(kDepth));
                Assert.That(active, Is.Zero);
            }
        }

        [Test]
        public void ConditionRefreshVisitsNodesReachedByChildrenAndNotifiersOnce()
        {
            BaseObjectState root = CreateNotifierGraph(out List<BaseObjectState> nodes);
            var visited = new List<string>();
            foreach (BaseObjectState node in nodes)
            {
                node.OnConditionRefresh = (_, source, _) => visited.Add(source.SymbolicName);
            }

            root.ConditionRefresh(m_context, [], true);

            string[] expected = ["Root", "A", "Shared", "B"];
            Assert.That(visited, Is.EqualTo(expected));
        }

        [Test]
        public void EventMonitoringCountsNodesReachedByChildrenAndNotifiersOnce()
        {
            BaseObjectState root = CreateNotifierGraph(out List<BaseObjectState> nodes);

            root.SetAreEventsMonitored(m_context, true, true);
            Assert.That(nodes.All(node => node.AreEventsMonitored), Is.True);

            // a node counted more than once would still be monitored after one decrement.
            foreach (BaseObjectState node in nodes)
            {
                node.SetAreEventsMonitored(m_context, false, false);
            }
            Assert.That(nodes.Any(node => node.AreEventsMonitored), Is.False);
        }

        [Test]
        public void ConditionRefreshReadsNotifiersAfterTheChildrenWereRefreshed()
        {
            var calls = new List<string>();
            var root = new RefreshObjectState(null, calls) { SymbolicName = "Root" };
            var child = new RefreshObjectState(root, calls) { SymbolicName = "Child" };
            var removed = new RefreshObjectState(null, calls) { SymbolicName = "Removed" };
            var added = new RefreshObjectState(null, calls) { SymbolicName = "Added" };
            root.AddChild(child);
            root.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, false, removed);
            child.OnConditionRefresh = (_, _, _) =>
            {
                root.RemoveNotifier(m_context, removed, false);
                root.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, false, added);
            };

            root.ConditionRefresh(m_context, [], true);

            string[] expected = ["Root", "Child", "Added"];
            Assert.That(calls, Is.EqualTo(expected));
        }

        [Test]
        public void EventMonitoringReadsNotifiersAfterTheChildrenWereVisited()
        {
            var root = new BaseObjectState(null) { SymbolicName = "Root" };
            var removed = new BaseObjectState(null) { SymbolicName = "Removed" };
            var added = new BaseObjectState(null) { SymbolicName = "Added" };
            var middle = new BaseObjectState(root) { SymbolicName = "Middle" };
            var child = new ChildrenCallbackObjectState(middle) { SymbolicName = "Child" };
            root.AddChild(middle);
            middle.AddChild(child);
            root.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, false, removed);
            middle.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, false, removed);
            child.OnGetChildren = () =>
            {
                child.OnGetChildren = null;
                foreach (BaseObjectState parent in new[] { root, middle })
                {
                    parent.RemoveNotifier(m_context, removed, false);
                    parent.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, false, added);
                }
            };

            root.SetAreEventsMonitored(m_context, true, true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(removed.AreEventsMonitored, Is.False);
                Assert.That(added.AreEventsMonitored, Is.True);
            }
        }

        [Test]
        public void ConditionRefreshOverrideWithItsOwnEventListSharesTheVisitedNodes()
        {
            var root = new BaseObjectState(null) { SymbolicName = "Root" };
            var custom = new OwnListRefreshObjectState(root) { SymbolicName = "Custom" };
            var shared = new BaseObjectState(root) { SymbolicName = "Shared" };
            root.AddChild(custom);
            root.AddChild(shared);
            custom.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, false, shared);
            IFilterTarget sharedEvent = Mock.Of<IFilterTarget>();
            IFilterTarget rootTargetEvent = Mock.Of<IFilterTarget>();
            var target = new BaseObjectState(null) { SymbolicName = "Target" };
            root.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, false, target);
            shared.OnConditionRefresh = (_, _, events) => events.Add(sharedEvent);
            target.OnConditionRefresh = (_, _, events) => events.Add(rootTargetEvent);
            var received = new List<IFilterTarget>();

            root.ConditionRefresh(m_context, received, true);

            using (Assert.EnterMultipleScope())
            {
                // the base call fills the list of the override, the outer walk keeps its own.
                Assert.That(custom.OwnEvents, Is.EqualTo(new[] { sharedEvent }));
                Assert.That(received, Is.EqualTo(new[] { sharedEvent, rootTargetEvent }));
            }
        }

        [Test]
        public void ConditionRefreshOverrideSeesTheEventsOfItsDescendantsAfterTheBaseCall()
        {
            var root = new BaseObjectState(null) { SymbolicName = "Root" };
            var custom = new CountingRefreshObjectState(root) { SymbolicName = "Custom" };
            var middle = new BaseObjectState(custom) { SymbolicName = "Middle" };
            var nested = new CountingRefreshObjectState(middle) { SymbolicName = "Nested" };
            var leaf = new BaseObjectState(nested) { SymbolicName = "Leaf" };
            root.AddChild(custom);
            custom.AddChild(middle);
            middle.AddChild(nested);
            nested.AddChild(leaf);
            middle.OnConditionRefresh = (_, _, events) => events.Add(Mock.Of<IFilterTarget>());
            leaf.OnConditionRefresh = (_, _, events) => events.Add(Mock.Of<IFilterTarget>());

            root.ConditionRefresh(m_context, [], true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(custom.EventsAfterBase, Is.EqualTo(2));
                Assert.That(nested.EventsAfterBase, Is.EqualTo(2));
            }
        }

        /// <summary>
        /// Root has the children A and B. Shared is a child of A and a notifier target of Root
        /// and B; Shared has Root as its notifier target, which closes a cycle.
        /// </summary>
        private BaseObjectState CreateNotifierGraph(out List<BaseObjectState> nodes)
        {
            var root = new BaseObjectState(null) { SymbolicName = "Root" };
            var a = new BaseObjectState(root) { SymbolicName = "A" };
            var b = new BaseObjectState(root) { SymbolicName = "B" };
            var shared = new BaseObjectState(a) { SymbolicName = "Shared" };
            root.AddChild(a);
            root.AddChild(b);
            a.AddChild(shared);
            root.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, false, shared);
            b.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, false, shared);
            shared.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, false, root);
            nodes = [root, a, b, shared];
            return root;
        }

        private static List<BaseObjectState> CreateChain()
        {
            var chain = new List<BaseObjectState>(kDepth) { new(null) { SymbolicName = "Root" } };
            for (int ii = 1; ii < kDepth; ii++)
            {
                var child = new BaseObjectState(chain[^1]) { SymbolicName = "Level" };
                chain[^1].AddChild(child);
                chain.Add(child);
            }
            return chain;
        }

        private static LifecycleObjectState CreateTree(out List<string> log)
        {
            log = [];
            var root = new LifecycleObjectState(null, log) { SymbolicName = "Root" };
            LifecycleObjectState a = AddChild(root, "A", log);
            AddChild(a, "A1", log);
            AddChild(a, "A2", log);
            LifecycleObjectState b = AddChild(root, "B", log);
            AddChild(b, "B1", log);
            return root;
        }

        private static LifecycleObjectState AddChild(NodeState parent, string name, List<string> log)
        {
            var child = new LifecycleObjectState(parent, log)
            {
                SymbolicName = name,
                BrowseName = QualifiedName.From(name)
            };
            parent.AddChild(child);
            return child;
        }

        private IEnumerable<BaseInstanceState> Descendants(NodeState node)
        {
            var children = new List<BaseInstanceState>();
            node.GetChildren(m_context, children);
            return children.SelectMany(child => Descendants(child).Prepend(child));
        }

        private sealed class LifecycleObjectState(NodeState? parent, List<string> log) : BaseObjectState(parent)
        {
            protected override void OnBeforeCreate(ISystemContext context, NodeState node)
            {
                log.Add("+" + SymbolicName);
                base.OnBeforeCreate(context, node);
            }

            protected override void OnAfterCreate(
                ISystemContext context,
                NodeState node,
                CancellationToken ct = default)
            {
                log.Add(SymbolicName);
                base.OnAfterCreate(context, node, ct);
            }

            protected override void OnBeforeDelete(ISystemContext context)
            {
                log.Add("-" + SymbolicName);
                base.OnBeforeDelete(context);
            }

            protected override void OnAfterDelete(ISystemContext context)
            {
                log.Add("x-" + SymbolicName);
                base.OnAfterDelete(context);
            }
        }

        private sealed class CustomDeleteObjectState(NodeState? parent) : BaseObjectState(parent)
        {
            public int DeleteCalls { get; private set; }

            public bool LeafDeletedBeforeReturn { get; private set; }

            public override void Delete(ISystemContext context)
            {
                base.Delete(context);
                DeleteCalls++;
                var children = new List<BaseInstanceState>();
                GetChildren(context, children);
                LeafDeletedBeforeReturn = children.All(
                    child => child is CustomDeleteObjectState { DeleteCalls: 1 });
            }
        }

        private sealed class ChildrenCallbackObjectState(NodeState? parent) : BaseObjectState(parent)
        {
            public Action? OnGetChildren { get; set; }

            public override void GetChildren(ISystemContext context, IList<BaseInstanceState> children)
            {
                OnGetChildren?.Invoke();
                base.GetChildren(context, children);
            }
        }

        private sealed class OwnListRefreshObjectState(NodeState? parent) : BaseObjectState(parent)
        {
            public List<IFilterTarget> OwnEvents { get; } = [];

            public override void ConditionRefresh(
                ISystemContext context,
                List<IFilterTarget> events,
                bool includeChildren)
            {
                base.ConditionRefresh(context, OwnEvents, includeChildren);
                events.AddRange(OwnEvents);
            }
        }

        private sealed class CountingRefreshObjectState(NodeState? parent) : BaseObjectState(parent)
        {
            public int EventsAfterBase { get; private set; }

            public override void ConditionRefresh(
                ISystemContext context,
                List<IFilterTarget> events,
                bool includeChildren)
            {
                base.ConditionRefresh(context, events, includeChildren);
                EventsAfterBase = events.Count;
            }
        }

        private sealed class RefreshObjectState(NodeState? parent, List<string> calls) : BaseObjectState(parent)
        {
            public bool SkipBase { get; set; }

            public override void ConditionRefresh(
                ISystemContext context,
                List<IFilterTarget> events,
                bool includeChildren)
            {
                calls.Add(SymbolicName);
                if (!SkipBase)
                {
                    base.ConditionRefresh(context, events, includeChildren);
                }
            }
        }
    }
}
