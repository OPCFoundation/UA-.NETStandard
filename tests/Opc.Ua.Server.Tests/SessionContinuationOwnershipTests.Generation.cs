// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    public sealed partial class SessionContinuationOwnershipTests
    {
        /// <summary>
        /// Continuation points identify only their issuing generation, not declared dependency owners.
        /// </summary>
        [Test]
        public void ContinuationIdentifiesOnlyItsIssuingGeneration()
        {
            var issuer = new Mock<IAsyncNodeManager>();
            var other = new Mock<IAsyncNodeManager>();
            using ContinuationPoint point = CreatePoint(issuer.Object);

            Assert.That(point.Generation!.TryGetGeneration(out NodeManagerGeneration? generation), Is.True);
            Assert.That(generation!.NodeManager, Is.SameAs(issuer.Object));
            Assert.That(point.Generation.Identifies(generation), Is.True);
            var registry = new NodeManagerGenerationRegistry();
            Assert.That(point.Generation.Identifies(registry.GetOrCreate(other.Object)), Is.False);
        }

        /// <summary>
        /// Retirement removes available continuations for the exact generation and invalidates checked-out points.
        /// </summary>
        [Test]
        public void GenerationRetirementInvalidatesOnlyItsContinuationPoints()
        {
            var holder = new SessionContinuationPoints(() => new NodeId(1), 3, 1, null);
            var issuer = new Mock<IAsyncNodeManager>();
            var unrelated = new Mock<IAsyncNodeManager>();
            var registry = new NodeManagerGenerationRegistry();
            NodeManagerGeneration generation = registry.GetOrCreate(issuer.Object);
            NodeManagerGeneration unrelatedGeneration = registry.GetOrCreate(unrelated.Object);
            using ContinuationPoint checkedOut = CreatePoint(generation);
            using ContinuationPoint available = CreatePoint(generation);
            using ContinuationPoint independent = CreatePoint(unrelatedGeneration);
            holder.SaveBrowse(checkedOut);
            holder.SaveBrowse(available);
            holder.SaveBrowse(independent);
            ByteString checkedOutToken = checkedOut.Id.ToByteArray().ToByteString();
            ByteString availableToken = available.Id.ToByteArray().ToByteString();
            ByteString independentToken = independent.Id.ToByteArray().ToByteString();

            Assert.That(holder.RestoreBrowse(checkedOutToken), Is.SameAs(checkedOut));
            holder.RemoveForGeneration(generation);

            Assert.That(holder.RestoreBrowse(availableToken), Is.Null);
            Assert.That(holder.RestoreBrowse(checkedOutToken), Is.Null);
            Assert.That(holder.HasBrowseForGeneration(unrelatedGeneration), Is.True);
            Assert.That(holder.HasBrowseForGeneration(generation), Is.True,
                "A checked-out point remains owned until its in-flight request releases it.");

            checkedOut.Dispose();

            Assert.That(holder.HasBrowseForGeneration(generation), Is.False);
            Assert.That(holder.RestoreBrowse(independentToken), Is.SameAs(independent));
            holder.Clear();
            GC.KeepAlive(unrelatedGeneration);
        }

        /// <summary>
        /// Creates a point that records an explicit generation, so several points can share one generation.
        /// </summary>
        private static ContinuationPoint CreatePoint(NodeManagerGeneration generation)
        {
            return new ContinuationPoint { Id = Guid.NewGuid(), Generation = generation.Reference };
        }
    }
}
