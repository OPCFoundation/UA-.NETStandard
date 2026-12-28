// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    public partial class AsyncCustomNodeManagerTests
    {
        /// <summary>
        /// Final disposal must clear outstanding holds and dispose every manager before reporting
        /// preparation failures, even when the caller awaits disposal again.
        /// </summary>
        [Test]
        public async Task DisposalAggregatesPreparationFailuresAfterManagerCleanupAsync()
        {
            var owner = new TestableAsyncCustomNodeManager(
                m_mockServer.Object, m_configuration, m_useSamplingGroups, m_mockLogger.Object, m_testNamespaceUri);
            var firstFailure = new InvalidOperationException("First consumer failed to retire.");
            var secondFailure = new InvalidOperationException("Second consumer failed to retire.");
            Mock<IAsyncNodeManager> first = CreateDisposableManager();
            Mock<IAsyncNodeManager> second = CreateDisposableManager();
            Mock<IAsyncNodeManager> unrelated = CreateDisposableManager();
            first.As<INodeManagerShutdown>().Setup(m => m.PrepareForShutdownAsync()).Throws(firstFailure);
            second.As<INodeManagerShutdown>().Setup(m => m.PrepareForShutdownAsync()).ThrowsAsync(secondFailure);
            using MasterNodeManager dispatcher = CreateDispatcher(owner, first.Object, second.Object, unrelated.Object);
            ushort ns = owner.NamespaceIndexes[0];
            var node = new BaseObjectState(null)
            {
                NodeId = new NodeId(123u, ns),
                BrowseName = new QualifiedName("Retained", ns)
            };
            await owner.AddPredefinedNodePublicAsync(owner.SystemContext, node).ConfigureAwait(false);
            using IDisposable? hold = dispatcher.TryAcquireRetainedNodeDependency(owner, node);
            Assert.That(hold, Is.Not.Null);

            AggregateException failure = await Assert.ThrowsAsync<AggregateException>(
                async () => await dispatcher.DisposeAsync().ConfigureAwait(false));
            Assert.That(failure.InnerExceptions.Select(ex => ex.GetBaseException()),
                Is.EquivalentTo(new[] { firstFailure, secondFailure }));
            Assert.That(dispatcher.AsyncNodeManagers, Is.Empty);
            Assert.That(owner.PredefinedNodes, Is.Empty);
            VerifyCleanupOnce();
            Assert.That(() => hold!.Dispose(), Throws.Nothing);

            AggregateException repeated = await Assert.ThrowsAsync<AggregateException>(
                async () => await dispatcher.DisposeAsync().ConfigureAwait(false));
            Assert.That(repeated, Is.SameAs(failure));
            VerifyCleanupOnce();

            void VerifyCleanupOnce()
            {
                first.As<INodeManagerShutdown>().Verify(m => m.PrepareForShutdownAsync(), Times.Once);
                second.As<INodeManagerShutdown>().Verify(m => m.PrepareForShutdownAsync(), Times.Once);
                first.As<IDisposable>().Verify(m => m.Dispose(), Times.Once);
                second.As<IDisposable>().Verify(m => m.Dispose(), Times.Once);
                unrelated.As<IDisposable>().Verify(m => m.Dispose(), Times.Once);
            }

            static Mock<IAsyncNodeManager> CreateDisposableManager()
            {
                var manager = new Mock<IAsyncNodeManager>();
                manager.As<IDisposable>();
                manager.SetupGet(m => m.NamespaceUris).Returns(Array.Empty<string>());
                return manager;
            }
        }
    }
}
