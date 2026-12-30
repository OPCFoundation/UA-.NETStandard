// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies which Nodes a Browse with a View finds in the View.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Parallelizable(ParallelScope.All)]
    public sealed class ViewMembershipTests
    {
        /// <summary>
        /// A View that organizes a Node of another server does not contain the local Node with
        /// the same NodeId.
        /// </summary>
        [Test]
        public async Task ViewWithARemoteTargetDoesNotContainTheLocalNodeAsync()
        {
            await using var harness = new Harness();
            BaseObjectState local = await harness.AddAsync(harness.First, "Local").ConfigureAwait(false);
            harness.View.AddReference(ReferenceTypeIds.Organizes, false,
                new ExpandedNodeId(local.NodeId, Harness.FirstUri, 1));

            Assert.That(await harness.BrowseAsync(harness.First, local).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadNodeNotInView));
        }

        /// <summary>
        /// A Node whose inverse Reference leads to a Node of another server is not in a View
        /// that contains the local Node with the same NodeId.
        /// </summary>
        [Test]
        public async Task NodeWithARemoteParentIsNotInTheViewAsync()
        {
            await using var harness = new Harness();
            BaseObjectState node = await harness.AddAsync(harness.First, "Node").ConfigureAwait(false);
            node.AddReference(ReferenceTypeIds.Organizes, true,
                new ExpandedNodeId(harness.View.NodeId, Harness.FirstUri, 1));

            Assert.That(await harness.BrowseAsync(harness.First, node).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadNodeNotInView));
        }

        /// <summary>
        /// Ancestors that their node manager creates on demand lead to the View.
        /// </summary>
        [Test]
        public async Task NodeBelowAnAncestorCreatedOnDemandIsInTheViewAsync()
        {
            await using var harness = new Harness();
            BaseObjectState root = harness.AddLazy(harness.Second, "Root", default);
            BaseObjectState folder = harness.AddLazy(harness.Second, "Folder", root.NodeId);
            BaseObjectState leaf = harness.AddLazy(harness.Second, "Leaf", folder.NodeId);
            BaseObjectState other = harness.AddLazy(harness.Second, "Other", default);
            harness.View.AddReference(ReferenceTypeIds.Organizes, false, root.NodeId);

            Assert.That(await harness.BrowseAsync(harness.Second, leaf).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));
            Assert.That(await harness.BrowseAsync(harness.Second, other).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadNodeNotInView));
        }

        /// <summary>
        /// The References of a replaced child Node of the View do not add Nodes to the View.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ReferencesOfAReplacedChildAreNotFollowedAsync(bool replaced)
        {
            NodeId groupId = Harness.Id("Group", 1);
            await using var harness = new Harness(replaced ? groupId : default);
            BaseObjectState member = await harness.AddAsync(harness.Second, "Member").ConfigureAwait(false);
            var group = new BaseObjectState(harness.View)
            {
                NodeId = groupId,
                BrowseName = new QualifiedName("Group", 1),
                ReferenceTypeId = ReferenceTypeIds.Organizes
            };
            group.AddReference(ReferenceTypeIds.Organizes, false, member.NodeId);
            harness.View.AddChild(group);
            if (replaced)
            {
                harness.AddLazy(harness.Second, "Group", harness.View.NodeId, 1);
            }

            Assert.That(await harness.BrowseAsync(harness.Second, member).ConfigureAwait(false),
                Is.EqualTo(replaced ? StatusCodes.BadNodeNotInView : StatusCodes.Good));
        }

        /// <summary>
        /// A Node below a replaced ancestor is in the View of the new ancestor, although its
        /// inverse Reference still holds the previous one.
        /// </summary>
        [Test]
        public async Task ReplacedAncestorLeadsToTheViewAsync()
        {
            NodeId groupId = Harness.Id("Group", 1);
            await using var harness = new Harness(groupId);
            BaseObjectState previous = await harness.AddAsync(harness.First, "Group").ConfigureAwait(false);
            var leaf = new BaseObjectState(previous)
            {
                NodeId = Harness.Id("Leaf", 1),
                BrowseName = new QualifiedName("Leaf", 1),
                ReferenceTypeId = ReferenceTypeIds.Organizes
            };
            harness.AddLazy(harness.Second, "Group", harness.View.NodeId, 1);

            Assert.That(await harness.BrowseAsync(harness.First, leaf).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// The content of the View is not read for a Node whose inverse References lead to the
        /// View, and at most once for all pages of a Browse.
        /// </summary>
        [Test]
        public async Task ContentOfTheViewIsReadOncePerBrowseAsync()
        {
            await using var harness = new Harness();
            int reads = 0;
            var content = new CountingNode(harness.View, () => reads++)
            {
                NodeId = Harness.Id("Content", 1),
                BrowseName = new QualifiedName("Content", 1),
                ReferenceTypeId = ReferenceTypeIds.Organizes
            };
            harness.View.AddChild(content);
            BaseObjectState node = await harness.AddAsync(harness.First, "Node").ConfigureAwait(false);
            node.AddReference(ReferenceTypeIds.Organizes, true, harness.View.NodeId);
            using ContinuationPoint first = harness.CreatePoint(node, 1);
            for (int ii = 0; ii < 3; ii++)
            {
                BaseObjectState member = await harness.AddAsync(harness.Second, "Member" + ii).ConfigureAwait(false);
                node.AddReference(ReferenceTypeIds.Organizes, false, member.NodeId);
            }

            var references = new List<ReferenceDescription>();
            ContinuationPoint? point = await harness.BrowsePageAsync(harness.First, first, references)
                .ConfigureAwait(false);
            Assert.That(point, Is.Not.Null);
            Assert.That(reads, Is.Zero);

            // References that lead out of the View need the content of the View.
            using ContinuationPoint second = harness.CreatePoint(node, 1);
            for (int ii = 0; ii < 3; ii++)
            {
                BaseObjectState outside = await harness.AddAsync(harness.Second, "Outside" + ii).ConfigureAwait(false);
                node.AddReference(ReferenceTypeIds.Organizes, true, outside.NodeId);
            }
            point = second;
            int pages = 0;
            references.Clear();
            while (point != null)
            {
                var page = new List<ReferenceDescription>();
                point = await harness.BrowsePageAsync(harness.First, point, page).ConfigureAwait(false);
                references.AddRange(page);
                pages++;
            }
            Assert.That(pages, Is.GreaterThan(2));
            Assert.That(references, Has.Count.EqualTo(4), "the View and three members");
            Assert.That(reads, Is.EqualTo(1));
        }

        /// <summary>
        /// A target that is only reachable through a forward hierarchical Reference of the browsed
        /// Node is in the View for the other References of the browsed Node too, in any order.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task TargetOfTheBrowsedNodeIsInTheViewForAllReferencesAsync(bool hierarchicalFirst)
        {
            await using var harness = new Harness();
            BaseObjectState node = await harness.AddAsync(harness.First, "Node").ConfigureAwait(false);
            BaseObjectState member = await harness.AddAsync(harness.Second, "Member").ConfigureAwait(false);
            BaseObjectState outside = await harness.AddAsync(harness.Second, "Outside").ConfigureAwait(false);
            node.AddReference(ReferenceTypeIds.Organizes, true, harness.View.NodeId);
            node.AddReference(ReferenceTypeIds.HasCondition, false, outside.NodeId);
            NodeId[] types = [ReferenceTypeIds.HasCondition, ReferenceTypeIds.Organizes];
            foreach (NodeId type in hierarchicalFirst ? [types[1], types[0]] : types)
            {
                node.AddReference(type, false, member.NodeId);
            }

            using ContinuationPoint point = harness.CreatePoint(node, 0);
            point.ReferenceTypeId = ReferenceTypeIds.References;
            point.BrowseDirection = BrowseDirection.Forward;
            var references = new List<ReferenceDescription>();
            await harness.BrowsePageAsync(harness.First, point, references).ConfigureAwait(false);

            Assert.That(references.ConvertAll(r => r.NodeId),
                Is.EqualTo(new[] { (ExpandedNodeId)member.NodeId, (ExpandedNodeId)member.NodeId }));
            Assert.That(references.ConvertAll(r => r.ReferenceTypeId), Is.EquivalentTo(types));
        }

        /// <summary>
        /// A Node of another node manager provides its References with the context of that node
        /// manager.
        /// </summary>
        [Test]
        public async Task NodeIsBrowsedWithTheContextOfItsNodeManagerAsync()
        {
            await using var harness = new Harness();
            object handle = new();
            harness.Second.SystemContext.SystemHandle = handle;
            var member = new HostedNode(handle, harness.View.NodeId)
            {
                NodeId = Harness.Id("Hosted", 2),
                BrowseName = new QualifiedName("Hosted", 2)
            };
            harness.Second.Lazy[member.NodeId] = member;
            BaseObjectState node = await harness.AddAsync(harness.First, "Node").ConfigureAwait(false);
            node.AddReference(ReferenceTypeIds.Organizes, true, harness.View.NodeId);
            node.AddReference(ReferenceTypeIds.HasCondition, false, member.NodeId);

            using ContinuationPoint point = harness.CreatePoint(node, 0);
            point.ReferenceTypeId = ReferenceTypeIds.HasCondition;
            var references = new List<ReferenceDescription>();
            await harness.BrowsePageAsync(harness.First, point, references).ConfigureAwait(false);

            Assert.That(references, Has.Count.EqualTo(1));
        }

        /// <summary>
        /// The children of a child Node are in the View only when a hierarchical Reference leads
        /// to that child Node.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ChildWithANonHierarchicalReferenceIsNotFollowedAsync(bool hierarchical)
        {
            await using var harness = new Harness();
            BaseObjectState member = await harness.AddAsync(harness.Second, "Member").ConfigureAwait(false);
            var alarm = new BaseObjectState(harness.View)
            {
                NodeId = Harness.Id("Alarm", 1),
                BrowseName = new QualifiedName("Alarm", 1),
                ReferenceTypeId = hierarchical ? ReferenceTypeIds.Organizes : ReferenceTypeIds.HasCondition
            };
            alarm.AddReference(ReferenceTypeIds.Organizes, false, member.NodeId);
            harness.View.AddChild(alarm);

            Assert.That(await harness.BrowseAsync(harness.Second, member).ConfigureAwait(false),
                Is.EqualTo(hierarchical ? StatusCodes.Good : StatusCodes.BadNodeNotInView));
        }

        /// <summary>
        /// A parent that cannot be read does not matter when another parent leads to the View or
        /// the View references the Node; otherwise its failure is reported.
        /// </summary>
        [TestCase("inverse", true)]
        [TestCase("inverse", false)]
        [TestCase("forward", true)]
        [TestCase("none", true)]
        [TestCase("none", false)]
        public async Task ParentThatCannotBeReadDoesNotHideTheViewAsync(string path, bool isServiceResult)
        {
            await using var harness = new Harness();
            BaseObjectState broken = harness.AddLazy(harness.Second, "Broken", default);
            harness.Second.Failures[broken.NodeId] = isServiceResult
                ? new ServiceResultException(StatusCodes.BadDeviceFailure)
                : new InvalidOperationException("broken");
            BaseObjectState folder = harness.AddLazy(harness.Second, "Folder", harness.View.NodeId);
            BaseObjectState node = await harness.AddAsync(harness.First, "Node").ConfigureAwait(false);
            node.AddReference(ReferenceTypeIds.Organizes, true, broken.NodeId);
            if (path == "inverse")
            {
                node.AddReference(ReferenceTypeIds.Organizes, true, folder.NodeId);
            }
            else if (path == "forward")
            {
                harness.View.AddReference(ReferenceTypeIds.Organizes, false, node.NodeId);
            }

            StatusCode expected = path != "none"
                ? StatusCodes.Good
                : isServiceResult ? StatusCodes.BadDeviceFailure : StatusCodes.BadUnexpectedError;
            Assert.That(await harness.BrowseAsync(harness.First, node).ConfigureAwait(false), Is.EqualTo(expected));
        }

        /// <summary>
        /// A parent that its node manager does not provide is not followed through the state that
        /// the child still holds.
        /// </summary>
        [TestCase(true, false)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        [TestCase(false, true)]
        public async Task HeldStateOfAParentThatIsNotProvidedIsNotFollowedAsync(bool fails, bool hasOtherParent)
        {
            await using var harness = new Harness();
            BaseObjectState parent = harness.AddLazy(harness.Second, "Parent", harness.View.NodeId);
            if (fails)
            {
                harness.Second.Failures[parent.NodeId] = new ServiceResultException(StatusCodes.BadDeviceFailure);
            }
            else
            {
                harness.Second.Lazy[parent.NodeId] = null!;
            }
            var node = new BaseObjectState(parent)
            {
                NodeId = Harness.Id("Node", 1),
                BrowseName = new QualifiedName("Node", 1),
                ReferenceTypeId = ReferenceTypeIds.Organizes
            };
            if (hasOtherParent)
            {
                BaseObjectState folder = harness.AddLazy(harness.Second, "Folder", harness.View.NodeId);
                node.AddReference(ReferenceTypeIds.Organizes, true, folder.NodeId);
            }

            StatusCode expected = hasOtherParent
                ? StatusCodes.Good
                : fails ? StatusCodes.BadDeviceFailure : StatusCodes.BadNodeNotInView;
            Assert.That(await harness.BrowseAsync(harness.First, node).ConfigureAwait(false), Is.EqualTo(expected));
        }

        /// <summary>
        /// A child of the View that cannot provide its own children does not matter for a Node
        /// that the View or another child references; otherwise its failure is reported.
        /// </summary>
        [TestCase("view")]
        [TestCase("sibling")]
        [TestCase("none")]
        public async Task ChildThatCannotProvideItsChildrenDoesNotHideTheViewAsync(string organizer)
        {
            await using var harness = new Harness();
            var broken = new BrokenChildrenNode(harness.View)
            {
                NodeId = Harness.Id("Broken", 1),
                BrowseName = new QualifiedName("Broken", 1),
                ReferenceTypeId = ReferenceTypeIds.Organizes
            };
            harness.View.AddChild(broken);
            var sibling = new BaseObjectState(harness.View)
            {
                NodeId = Harness.Id("Sibling", 1),
                BrowseName = new QualifiedName("Sibling", 1),
                ReferenceTypeId = ReferenceTypeIds.Organizes
            };
            harness.View.AddChild(sibling);
            BaseObjectState node = await harness.AddAsync(harness.Second, "Node").ConfigureAwait(false);
            if (organizer != "none")
            {
                (organizer == "view" ? harness.View : (NodeState)sibling)
                    .AddReference(ReferenceTypeIds.Organizes, false, node.NodeId);
            }

            Assert.That(await harness.BrowseAsync(harness.Second, node).ConfigureAwait(false),
                Is.EqualTo(organizer == "none" ? StatusCodes.BadUnexpectedError : StatusCodes.Good));
        }

        /// <summary>
        /// A Reference whose target cannot be checked is left out and does not end the Browse.
        /// </summary>
        [Test]
        public async Task ReferenceThatCannotBeCheckedDoesNotEndTheBrowseAsync()
        {
            await using var harness = new Harness();
            BaseObjectState broken = harness.AddLazy(harness.Second, "Broken", default);
            harness.Second.Failures[broken.NodeId] = new InvalidOperationException("broken");
            BaseObjectState node = await harness.AddAsync(harness.First, "Node").ConfigureAwait(false);
            node.AddReference(ReferenceTypeIds.Organizes, true, broken.NodeId);
            node.AddReference(ReferenceTypeIds.Organizes, true, harness.View.NodeId);

            using ContinuationPoint point = harness.CreatePoint(node, 0);
            var references = new List<ReferenceDescription>();
            await harness.BrowsePageAsync(harness.First, point, references).ConfigureAwait(false);

            Assert.That(references.ConvertAll(r => r.NodeId),
                Is.EqualTo(new[] { (ExpandedNodeId)harness.View.NodeId }));
        }

        /// <summary>
        /// A Node of another server is in the View for every Reference to it when the View or the
        /// browsed Node organizes it.
        /// </summary>
        [TestCase("view", 1)]
        [TestCase("source", 2)]
        [TestCase("none", 0)]
        public async Task RemoteMemberIsInTheViewForAllReferencesAsync(string organizer, int expected)
        {
            await using var harness = new Harness();
            var remote = new ExpandedNodeId(Harness.Id("Remote", 1), "urn:remote", 1);
            var other = new ExpandedNodeId(Harness.Id("Remote", 1), "urn:remote", 2);
            BaseObjectState node = await harness.AddAsync(harness.First, "Node").ConfigureAwait(false);
            node.AddReference(ReferenceTypeIds.Organizes, true, harness.View.NodeId);
            node.AddReference(ReferenceTypeIds.HasCondition, false, remote);
            node.AddReference(ReferenceTypeIds.HasCondition, false, other);
            if (organizer != "none")
            {
                (organizer == "view" ? harness.View : (NodeState)node)
                    .AddReference(ReferenceTypeIds.Organizes, false, remote);
            }

            using ContinuationPoint point = harness.CreatePoint(node, 0);
            point.ReferenceTypeId = ReferenceTypeIds.References;
            point.BrowseDirection = BrowseDirection.Forward;
            var references = new List<ReferenceDescription>();
            await harness.BrowsePageAsync(harness.First, point, references).ConfigureAwait(false);

            Assert.That(references, Has.Count.EqualTo(expected));
            Assert.That(references.ConvertAll(r => r.NodeId), Has.All.EqualTo(remote));
        }

        /// <summary>
        /// An ancestor that its node manager holds only in the cache of the handle lookup leads
        /// to the View.
        /// </summary>
        [Test]
        public async Task AncestorInTheLookupCacheLeadsToTheViewAsync()
        {
            await using var harness = new Harness();
            BaseObjectState folder = harness.AddLazy(harness.Second, "Folder", harness.View.NodeId);
            harness.Second.CacheOnly.Add(folder.NodeId);
            BaseObjectState node = await harness.AddAsync(harness.First, "Node").ConfigureAwait(false);
            node.AddReference(ReferenceTypeIds.Organizes, true, folder.NodeId);

            Assert.That(await harness.BrowseAsync(harness.First, node).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// Knows its parent only with the system handle of its node manager.
        /// </summary>
        private sealed class HostedNode(object handle, NodeId parentId) : BaseObjectState(null)
        {
            protected override void PopulateBrowser(ISystemContext context, NodeBrowser browser)
            {
                base.PopulateBrowser(context, browser);
                if (ReferenceEquals((context as ServerSystemContext)?.SystemHandle, handle) &&
                    browser.IsRequired(ReferenceTypeIds.Organizes, true))
                {
                    browser.Add(ReferenceTypeIds.Organizes, true, parentId);
                }
            }
        }

        private sealed class BrokenChildrenNode(NodeState parent) : BaseObjectState(parent)
        {
            public override void GetChildren(ISystemContext context, IList<BaseInstanceState> children)
            {
                throw new InvalidOperationException("broken");
            }
        }

        private sealed class CountingNode(NodeState parent, Action onBrowse) : BaseObjectState(parent)
        {
            protected override void PopulateBrowser(ISystemContext context, NodeBrowser browser)
            {
                onBrowse();
                base.PopulateBrowser(context, browser);
            }
        }

        private sealed class Harness : IAsyncDisposable
        {
            public const string FirstUri = DeterministicServerMock.TestNamespaceUri;
            private const string kSecondUri = "urn:opcfoundation:server:tests:viewmembership";

            /// <summary>
            /// Creates the view test fixture with an optional replacement node.
            /// </summary>
            /// <param name="overridden">The Node of the first node manager that the second one replaces.</param>
            public Harness(NodeId overridden = default)
            {
                Mock<IServerInternal> server = DeterministicServerMock.Create(out _);
                server.Object.NamespaceUris.Append(kSecondUri);
                TypeTable types = server.Object.TypeTree;
                types.AddSubtype(ReferenceTypeIds.References, NodeId.Null);
                types.AddSubtype(ReferenceTypeIds.HierarchicalReferences, ReferenceTypeIds.References);
                types.AddSubtype(ReferenceTypeIds.Organizes, ReferenceTypeIds.HierarchicalReferences);
                types.AddSubtype(ReferenceTypeIds.HasCondition, ReferenceTypeIds.References);
                var configuration = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
                INodeProviderContext context = server.Object.AsNodeProviderContext();
                First = new ViewNodeManager(context, configuration, FirstUri, default);
                Second = new ViewNodeManager(context, configuration, kSecondUri, overridden);
                m_master = DeterministicServerMock.CreateMasterNodeManager(server, [First, Second]);
                View = new ViewState
                {
                    NodeId = Id("View", 1),
                    BrowseName = new QualifiedName("View", 1)
                };
                First.Lazy[View.NodeId] = View;
            }

            public ViewNodeManager First { get; }

            public ViewNodeManager Second { get; }

            public ViewState View { get; }

            public static NodeId Id(string name, ushort namespaceIndex)
            {
                return new NodeId(name, namespaceIndex);
            }

            public async Task<BaseObjectState> AddAsync(ViewNodeManager manager, string name)
            {
                BaseObjectState node = Create(name, manager.NamespaceIndex);
                await manager.AddressSpace.AddNodeAsync(
                    node,
                    new AddNodeOptions { EmitModelChange = false }).ConfigureAwait(false);
                return node;
            }

            public BaseObjectState AddLazy(
                ViewNodeManager manager, string name, NodeId parentId, ushort namespaceIndex = 0)
            {
                BaseObjectState node = Create(name, namespaceIndex == 0 ? manager.NamespaceIndex : namespaceIndex);
                if (!parentId.IsNull)
                {
                    node.AddReference(ReferenceTypeIds.Organizes, true, parentId);
                }
                manager.Lazy[node.NodeId] = node;
                return node;
            }

            public ContinuationPoint CreatePoint(NodeState node, uint maxResults)
            {
                return new ContinuationPoint
                {
                    Id = Guid.NewGuid(),
                    NodeToBrowse = new NodeHandle { NodeId = node.NodeId, Node = node, Validated = true },
                    View = new ViewDescription { ViewId = View.NodeId },
                    MaxResultsToReturn = maxResults,
                    ResultMask = BrowseResultMask.All,
                    BrowseDirection = BrowseDirection.Both,
                    ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                    IncludeSubtypes = true
                };
            }

            public async Task<ContinuationPoint?> BrowsePageAsync(
                ViewNodeManager manager, ContinuationPoint point, List<ReferenceDescription> references)
            {
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.Browse, RequestLifetime.None);
                ((IRequestRouting)m_master).PinRequest(context);
                return await manager.BrowseAsync(context, point, references).ConfigureAwait(false);
            }

            public async Task<StatusCode> BrowseAsync(ViewNodeManager manager, NodeState node)
            {
                using ContinuationPoint point = CreatePoint(node, 0);
                try
                {
                    await BrowsePageAsync(manager, point, []).ConfigureAwait(false);
                    return StatusCodes.Good;
                }
                catch (ServiceResultException exception)
                {
                    return exception.StatusCode;
                }
            }

            public async ValueTask DisposeAsync()
            {
                await m_master.DisposeAsync().ConfigureAwait(false);
            }

            private static BaseObjectState Create(string name, ushort namespaceIndex)
            {
                return new BaseObjectState(null)
                {
                    NodeId = Id(name, namespaceIndex),
                    BrowseName = new QualifiedName(name, namespaceIndex)
                };
            }

            private readonly MasterNodeManager m_master;
        }

        /// <summary>
        /// Provides the Nodes in <see cref="Lazy"/> only when their handle is validated, and those
        /// in <see cref="CacheOnly"/> only with the cache of the handle lookup.
        /// </summary>
        private sealed class ViewNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            string namespaceUri,
            NodeId overridden)
            : AsyncCustomNodeManager(server, configuration, namespaceUri), INodeManagerNodeOverrides
        {
            public Dictionary<NodeId, NodeState> Lazy { get; } = [];

            public Dictionary<NodeId, Exception> Failures { get; } = [];

            public HashSet<NodeId> CacheOnly { get; } = [];

            public ArrayOf<NodeId> OverriddenNodeIds { get; } = overridden.IsNull ? [] : [overridden];

            protected override ValueTask<NodeHandle> GetManagerHandleAsync(
                ServerSystemContext context,
                NodeId nodeId,
                IDictionary<NodeId, NodeState> cache,
                CancellationToken cancellationToken = default)
            {
                if (!Lazy.TryGetValue(nodeId, out NodeState? node))
                {
                    return base.GetManagerHandleAsync(context, nodeId, cache, cancellationToken);
                }
                if (CacheOnly.Contains(nodeId))
                {
                    cache[nodeId] = node;
                }
                return new ValueTask<NodeHandle>(new NodeHandle { NodeId = nodeId });
            }

            protected override ValueTask<NodeState> ValidateNodeAsync(
                ServerSystemContext context,
                NodeHandle handle,
                IDictionary<NodeId, NodeState> cache,
                CancellationToken cancellationToken = default)
            {
                if (Failures.TryGetValue(handle.NodeId, out Exception? failure))
                {
                    throw failure;
                }
                if (CacheOnly.Contains(handle.NodeId))
                {
                    return new ValueTask<NodeState>(
                        cache != null && cache.TryGetValue(handle.NodeId, out NodeState? cached) ? cached : null!);
                }
                return Lazy.TryGetValue(handle.NodeId, out NodeState? node)
                    ? new ValueTask<NodeState>(node)
                    : base.ValidateNodeAsync(context, handle, cache, cancellationToken);
            }
        }
    }
}
