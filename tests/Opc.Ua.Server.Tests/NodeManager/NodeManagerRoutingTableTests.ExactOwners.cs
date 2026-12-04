// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#pragma warning disable CS0618, UA0031 // Exercises intentionally retained synchronous compatibility.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    public sealed partial class NodeManagerRoutingTableTests
    {
        /// <summary>
        /// Retiring one manager must not remove another instance that compares equal.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void BatchRetirementKeepsDistinctEqualManager(bool removeFirst)
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager first = CreateEqualRoutingManager();
            IAsyncNodeManager second = CreateEqualRoutingManager();
            table.Add(first, BatchNamespaceIndexes);
            table.Add(second, BatchNamespaceIndexes);
            NodeManagerGeneration firstGeneration = table.GetGeneration(first);
            NodeManagerGeneration secondGeneration = table.GetGeneration(second);
            IAsyncNodeManager removed = removeFirst ? first : second;
            IAsyncNodeManager retained = removeFirst ? second : first;
            NodeManagerGeneration removedGeneration = removeFirst ? firstGeneration : secondGeneration;
            NodeManagerGeneration retainedGeneration = removeFirst ? secondGeneration : firstGeneration;
            Assert.That(first, Is.EqualTo(second));

            using NodeManagerRoutingTable.PreparedRoutes routes = PrepareExactOwnerBatch(table, [], [removed]);
            routes.Reserve();
            routes.Publish();

            Assert.That(table.Revision.NodeManagers, Has.Length.EqualTo(1));
            Assert.That(table.Revision.NodeManagers[0], Is.SameAs(retained));
            AssertSingleManagerRoute(table.NamespaceManagers, 2, retained);
            Assert.That(table.Contains(removed), Is.False);
            Assert.That(table.GetGeneration(retained), Is.SameAs(retainedGeneration));
            Assert.That(removedGeneration.Gate.State, Is.EqualTo(NodeManagerGenerationState.Retiring));
            Assert.That(retainedGeneration.Gate.State, Is.EqualTo(NodeManagerGenerationState.Live));
        }

        /// <summary>
        /// A stale equal instance cannot retire the currently registered instance.
        /// </summary>
        [Test]
        public void BatchRejectsStaleEqualRetirement()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager registered = CreateEqualRoutingManager();
            IAsyncNodeManager stale = CreateEqualRoutingManager();
            table.Add(registered, BatchNamespaceIndexes);
            NodeManagerRoutingTable.RoutingSnapshot before = table.Revision;
            NodeManagerGeneration generation = table.GetGeneration(registered);
            Assert.That(registered, Is.EqualTo(stale));
            NodeManagerRoutingTable.PreparedRoutes? unexpected = null;
            try
            {
                Assert.Throws<InvalidOperationException>(() => unexpected = PrepareExactOwnerBatch(table, [], [stale]));
            }
            finally
            {
                unexpected?.Dispose();
            }

            Assert.That(table.Revision, Is.SameAs(before));
            AssertSingleManagerRoute(table.NamespaceManagers, 2, registered);
            Assert.That(generation.Gate.State, Is.EqualTo(NodeManagerGenerationState.Live));
        }

        /// <summary>
        /// Sharing a physical manager does not make two custom facades the same retirement owner.
        /// </summary>
        [Test]
        public void BatchRejectsDifferentCustomFacadeOverSameResource()
        {
            var table = new NodeManagerRoutingTable();
            INodeManager synchronous = new Mock<INodeManager>().Object;
            IAsyncNodeManager registered = CreateEqualRoutingManager(synchronous);
            IAsyncNodeManager other = CreateEqualRoutingManager(synchronous);
            table.Add(registered, BatchNamespaceIndexes);
            NodeManagerGeneration generation = table.GetGeneration(registered);
            NodeManagerRoutingTable.RoutingSnapshot before = table.Revision;
            NodeManagerRoutingTable.PreparedRoutes? unexpected = null;
            try
            {
                Assert.Throws<InvalidOperationException>(() => unexpected = PrepareExactOwnerBatch(table, [], [other]));
            }
            finally
            {
                unexpected?.Dispose();
            }

            Assert.That(table.Revision, Is.SameAs(before));
            AssertSingleManagerRoute(table.NamespaceManagers, 2, registered);
            Assert.That(generation.Gate.State, Is.EqualTo(NodeManagerGenerationState.Live));
        }

        /// <summary>
        /// A distinct equal candidate remains eligible for publication.
        /// </summary>
        [Test]
        public void BatchAddsDistinctEqualCandidate()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager registered = CreateEqualRoutingManager();
            IAsyncNodeManager candidate = CreateEqualRoutingManager();
            table.Add(registered, BatchNamespaceIndexes);
            NodeManagerGeneration generation = table.Generations.CreateAddition(candidate);
            var prepared = new PreparedNodeManager(candidate, [], generation);
            Assert.That(registered, Is.EqualTo(candidate));

            using NodeManagerRoutingTable.PreparedRoutes routes = PrepareExactOwnerBatch(table, [prepared], []);
            routes.Reserve();
            routes.Publish();

            IReadOnlyList<IAsyncNodeManager> ordered = table.NamespaceManagers[2];
            Assert.That(ordered, Has.Count.EqualTo(2));
            Assert.That(ordered[0], Is.SameAs(registered));
            Assert.That(ordered[1], Is.SameAs(candidate));
            Assert.That(table.GetGeneration(candidate), Is.SameAs(generation));
            Assert.That(generation.Gate.State, Is.EqualTo(NodeManagerGenerationState.Live));
        }

        /// <summary>
        /// Publishing and retiring one shared facade preserves every other exact owner and namespace route.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void BatchSharedResourceFacadesKeepIndependentRoutesAndRetirement(bool registerRawResource)
        {
            var table = new NodeManagerRoutingTable();
            var resource = new Mock<IAsyncNodeManager>();
            var synchronous = new SyncNodeManagerAdapter(resource.Object);
            resource.SetupGet(value => value.SyncNodeManager).Returns(synchronous);
            IAsyncNodeManager first = CreateEqualRoutingManager(synchronous);
            IAsyncNodeManager second = CreateEqualRoutingManager(synchronous);
            if (registerRawResource)
            {
                table.Add(resource.Object, BatchNamespaceIndexes);
            }
            table.Add(first, BatchNamespaceIndexes);
            NodeManagerGeneration original = table.GetGeneration(first);
            NodeManagerGeneration added = table.Generations.CreateAddition(second);
            var prepared = new PreparedNodeManager(second, [], added);
            using (NodeManagerRoutingTable.PreparedRoutes publication = PrepareExactOwnerBatch(table, [prepared], []))
            {
                publication.Reserve();
                publication.Publish();
            }
            Assert.That(table.GetGeneration(first), Is.SameAs(original));
            Assert.That(table.GetGeneration(second), Is.SameAs(added));
            Assert.That(added, Is.Not.SameAs(original));
            Assert.That(table.NamespaceManagers[2], Has.Count.EqualTo(registerRawResource ? 3 : 2));
            Assert.That(table.Revision.TryGetSourceGeneration(resource.Object, out _), Is.False);

            using (NodeManagerRoutingTable.PreparedRoutes retirement = PrepareExactOwnerBatch(table, [], [first]))
            {
                retirement.Reserve();
                retirement.Publish();
            }
            Assert.That(table.Contains(first), Is.False);
            Assert.That(table.Contains(second), Is.True);
            Assert.That(table.NamespaceManagers[2], Has.Count.EqualTo(registerRawResource ? 2 : 1));
            Assert.That(table.NamespaceManagers[2][registerRawResource ? 1 : 0], Is.SameAs(second));
            Assert.That(original.Gate.State, Is.EqualTo(NodeManagerGenerationState.Retiring));
            Assert.That(added.Gate.State, Is.EqualTo(NodeManagerGenerationState.Live));
            if (registerRawResource)
            {
                Assert.That(table.NamespaceManagers[2][0], Is.SameAs(resource.Object));
                Assert.That(table.GetGeneration(resource.Object).Gate.State,
                    Is.EqualTo(NodeManagerGenerationState.Live));
            }
        }

        /// <summary>
        /// A publication cannot contain the same prepared manager twice.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void BatchRejectsDuplicateExactCandidate(bool separatePreparedHandles)
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager manager = CreateEqualRoutingManager();
            NodeManagerGeneration generation = table.Generations.CreateAddition(manager);
            var first = new PreparedNodeManager(manager, [], generation);
            PreparedNodeManager second = separatePreparedHandles
                ? new PreparedNodeManager(manager, [], generation)
                : first;
            NodeManagerRoutingTable.RoutingSnapshot before = table.Revision;
            NodeManagerRoutingTable.PreparedRoutes? unexpected = null;
            try
            {
                Assert.That(
                    () => unexpected = PrepareExactOwnerBatch(table, [first, second], []),
                    Throws.InvalidOperationException.With.Message.EqualTo(
                        "A batch candidate was supplied more than once."));
            }
            finally
            {
                unexpected?.Dispose();
            }

            Assert.That(table.Revision, Is.SameAs(before));
            Assert.That(generation.Gate.State, Is.EqualTo(NodeManagerGenerationState.Prepared));
            Assert.DoesNotThrow(first.ValidateForPublication);
            Assert.DoesNotThrow(second.ValidateForPublication);
        }

        /// <summary>
        /// One registered owner cannot be replaced by two candidates in the same publication.
        /// </summary>
        [Test]
        public void BatchRejectsDuplicateReplacementPredecessor()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager predecessor = CreateEqualRoutingManager();
            table.Add(predecessor, BatchNamespaceIndexes);
            NodeManagerGeneration current = table.GetGeneration(predecessor);
            IAsyncNodeManager firstManager = CreateEqualRoutingManager();
            IAsyncNodeManager secondManager = CreateEqualRoutingManager();
            NodeManagerGeneration firstGeneration = table.Generations.CreateReplacement(current, firstManager);
            NodeManagerGeneration secondGeneration =
                table.Generations.CreateReplacement(current, secondManager);
            var first = new PreparedNodeManager(firstManager, [], firstGeneration, predecessor);
            var second = new PreparedNodeManager(secondManager, [], secondGeneration, predecessor);
            NodeManagerRoutingTable.RoutingSnapshot before = table.Revision;
            NodeManagerRoutingTable.PreparedRoutes? unexpected = null;
            try
            {
                Assert.That(
                    () => unexpected = PrepareExactOwnerBatch(table, [first, second], []),
                    Throws.InvalidOperationException.With.Message.EqualTo(
                        "A batch predecessor was supplied more than once."));
            }
            finally
            {
                unexpected?.Dispose();
            }

            Assert.That(table.Revision, Is.SameAs(before));
            Assert.That(current.Gate.State, Is.EqualTo(NodeManagerGenerationState.Live));
            Assert.That(firstGeneration.Gate.State, Is.EqualTo(NodeManagerGenerationState.Prepared));
            Assert.That(secondGeneration.Gate.State, Is.EqualTo(NodeManagerGenerationState.Prepared));
            AssertSingleManagerRoute(table.NamespaceManagers, 2, predecessor);
        }

        /// <summary>
        /// Replacements of distinct equal managers retain their exact routing positions.
        /// </summary>
        [Test]
        public void BatchReplacesDistinctEqualManagersInTheirOwnRoutePositions()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager first = CreateEqualRoutingManager();
            IAsyncNodeManager second = CreateEqualRoutingManager();
            IAsyncNodeManager firstReplacement = CreateEqualRoutingManager();
            IAsyncNodeManager secondReplacement = CreateEqualRoutingManager();
            table.Add(first, BatchNamespaceIndexes);
            table.Add(second, BatchNamespaceIndexes);
            NodeManagerGeneration firstGeneration = table.GetGeneration(first);
            NodeManagerGeneration secondGeneration = table.GetGeneration(second);
            NodeManagerGeneration nextFirst =
                table.Generations.CreateReplacement(firstGeneration, firstReplacement);
            NodeManagerGeneration nextSecond =
                table.Generations.CreateReplacement(secondGeneration, secondReplacement);
            var firstPrepared = new PreparedNodeManager(firstReplacement, [], nextFirst, first);
            var secondPrepared = new PreparedNodeManager(secondReplacement, [], nextSecond, second);

            using NodeManagerRoutingTable.PreparedRoutes routes =
                PrepareExactOwnerBatch(table, [firstPrepared, secondPrepared], []);
            routes.Reserve();
            routes.Publish();

            IReadOnlyList<IAsyncNodeManager> ordered = table.NamespaceManagers[2];
            Assert.That(ordered, Has.Count.EqualTo(2));
            Assert.That(ordered[0], Is.SameAs(firstReplacement));
            Assert.That(ordered[1], Is.SameAs(secondReplacement));
            Assert.That(table.GetGeneration(firstReplacement), Is.SameAs(nextFirst));
            Assert.That(table.GetGeneration(secondReplacement), Is.SameAs(nextSecond));
            Assert.That(firstGeneration.Gate.State, Is.EqualTo(NodeManagerGenerationState.Retiring));
            Assert.That(secondGeneration.Gate.State, Is.EqualTo(NodeManagerGenerationState.Retiring));
        }

        /// <summary>
        /// Replacing the first of several equal managers preserves its dispatch position.
        /// </summary>
        [Test]
        public void BatchOrdersReplacementBeforeDistinctEqualSurvivors()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager first = CreateEqualRoutingManager();
            IAsyncNodeManager second = CreateEqualRoutingManager();
            IAsyncNodeManager third = CreateEqualRoutingManager();
            IAsyncNodeManager replacement = CreateEqualRoutingManager();
            table.Add(first, BatchNamespaceIndexes);
            table.Add(second, BatchNamespaceIndexes);
            table.Add(third, BatchNamespaceIndexes);
            NodeManagerGeneration generation = table.Generations.CreateReplacement(
                table.GetGeneration(first), replacement);
            var prepared = new PreparedNodeManager(replacement, [], generation, first);

            using NodeManagerRoutingTable.PreparedRoutes routes = PrepareExactOwnerBatch(table, [prepared], []);
            routes.Reserve();
            routes.Publish();

            IReadOnlyList<IAsyncNodeManager> ordered = table.NamespaceManagers[2];
            Assert.That(ordered, Has.Count.EqualTo(3));
            Assert.That(ordered[0], Is.SameAs(replacement));
            Assert.That(ordered[1], Is.SameAs(second));
            Assert.That(ordered[2], Is.SameAs(third));
        }

        private static NodeManagerRoutingTable.PreparedRoutes PrepareExactOwnerBatch(
            NodeManagerRoutingTable table,
            ArrayOf<PreparedNodeManager> candidates,
            ArrayOf<IAsyncNodeManager> removed)
        {
            return table.PrepareBatch(
                candidates, removed, _ => BatchNamespaceIndexes,
                new TypeTable(new NamespaceTable()), (EncodeableFactory)EncodeableFactory.Create());
        }

        /// <summary>
        /// Creates an equal-valued custom facade, optionally over a shared synchronous resource.
        /// </summary>
        private static IAsyncNodeManager CreateEqualRoutingManager(INodeManager? resource = null)
        {
            var manager = new Mock<IAsyncNodeManager>();
            manager.SetupGet(value => value.SyncNodeManager).Returns(resource ?? new Mock<INodeManager>().Object);
            manager.Setup(value => value.Equals(It.IsAny<object>()))
                .Returns((object other) => other is IAsyncNodeManager candidate &&
                    s_equalRoutingManagers.TryGetValue(candidate, out _));
            manager.Setup(value => value.GetHashCode()).Returns(1);
            s_equalRoutingManagers.Add(manager.Object, manager);
            return manager.Object;
        }

        /// <summary>
        /// The equal-valued facades, compared by membership rather than by instance.
        /// </summary>
        private static readonly ConditionalWeakTable<IAsyncNodeManager, Mock<IAsyncNodeManager>> s_equalRoutingManagers =
            new();
    }
}
