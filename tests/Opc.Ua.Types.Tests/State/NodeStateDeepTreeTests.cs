// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
