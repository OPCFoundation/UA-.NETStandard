// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies that Read and Write are dispatched only to the node managers that serve
    /// the namespaces of the requested nodes, with unchanged results.
    /// </summary>
    [TestFixture]
    [Category("MasterNodeManager")]
    [Parallelizable]
    public sealed class NodeManagerDispatchRoutingTests
    {
        private const string kNamespaceA = "http://test.org/UA/RoutingA/";
        private const string kNamespaceB = "http://test.org/UA/RoutingB/";

        [Test]
        public async Task ReadCallsOnlyTheNodeManagersOfTheRequestedNamespaceAsync()
        {
            await RunAsync(async (sut, a, b, nsA, nsB) =>
            {
                (ArrayOf<DataValue> values, _) = await sut.ReadAsync(
                    Context(), 0, TimestampsToReturn.Neither,
                    [Value(new NodeId(1, nsA)), Value(new NodeId(2, nsA))]).ConfigureAwait(false);

                Assert.That(values[0].WrappedValue, Is.EqualTo(new Variant("A")));
                Assert.That(values[1].WrappedValue, Is.EqualTo(new Variant("A")));
                Assert.That(a.ReadCalls, Is.EqualTo(1));
                Assert.That(b.ReadCalls, Is.Zero, "a node manager without a requested namespace is skipped");
            }).ConfigureAwait(false);
        }

        [Test]
        public async Task ReadCallsEveryOwningNodeManagerOnceAndKeepsResultOrderAsync()
        {
            await RunAsync(async (sut, a, b, nsA, nsB) =>
            {
                (ArrayOf<DataValue> values, _) = await sut.ReadAsync(
                    Context(), 0, TimestampsToReturn.Neither,
                    [
                        Value(new NodeId(1, nsB)),
                        Value(new NodeId(1, nsA)),
                        Value(new NodeId(2, nsB))
                    ]).ConfigureAwait(false);

                Assert.That(values[0].WrappedValue, Is.EqualTo(new Variant("B")));
                Assert.That(values[1].WrappedValue, Is.EqualTo(new Variant("A")));
                Assert.That(values[2].WrappedValue, Is.EqualTo(new Variant("B")));
                Assert.That(a.ReadCalls, Is.EqualTo(1));
                Assert.That(b.ReadCalls, Is.EqualTo(1));
            }).ConfigureAwait(false);
        }

        [Test]
        public async Task ReadOfAnUnroutedNamespaceCallsNoOtherNodeManagerAsync()
        {
            await RunAsync(async (sut, a, b, nsA, nsB) =>
            {
                (ArrayOf<DataValue> values, _) = await sut.ReadAsync(
                    Context(), 0, TimestampsToReturn.Neither,
                    [Value(new NodeId(1, nsA)), Value(new NodeId(1, 250))]).ConfigureAwait(false);

                Assert.That(values[0].WrappedValue, Is.EqualTo(new Variant("A")));
                Assert.That(values[1].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                Assert.That(a.ReadCalls, Is.EqualTo(1));
                Assert.That(b.ReadCalls, Is.Zero, "a node no node manager resolves is routed to none");
            }).ConfigureAwait(false);
        }

        [Test]
        public async Task ReadOfOnlyInvalidItemsCallsNoNodeManagerAsync()
        {
            await RunAsync(async (sut, a, b, nsA, nsB) =>
            {
                (ArrayOf<DataValue> values, _) = await sut.ReadAsync(
                    Context(), 0, TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = new NodeId(1, nsA), AttributeId = 999 }]).ConfigureAwait(false);

                Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.BadAttributeIdInvalid));
                Assert.That(a.ReadCalls, Is.Zero);
                Assert.That(b.ReadCalls, Is.Zero);
            }).ConfigureAwait(false);
        }

        [Test]
        public async Task SharedNamespaceKeepsDispatchOrderBetweenItsNodeManagersAsync()
        {
            // the first node manager of a namespace in dispatch order that resolves the node
            // owns it; the second one is not called.
            var second = new FakeNodeManager("A2", kNamespaceA);
            await RunAsync(async (sut, a, b, nsA, nsB) =>
            {
                Assert.That(sut.NamespaceManagers[nsA], Has.Count.EqualTo(2));

                (ArrayOf<DataValue> values, _) = await sut.ReadAsync(
                    Context(), 0, TimestampsToReturn.Neither,
                    [Value(new NodeId(1, nsA))]).ConfigureAwait(false);

                Assert.That(values[0].WrappedValue, Is.EqualTo(new Variant("A")));
                Assert.That(a.ReadCalls, Is.EqualTo(1));
                Assert.That(second.ReadCalls, Is.Zero);
                Assert.That(b.ReadCalls, Is.Zero);
            }, second).ConfigureAwait(false);
        }

        [Test]
        public async Task WriteCallsOnlyTheNodeManagersOfTheRequestedNamespaceAsync()
        {
            await RunAsync(async (sut, a, b, nsA, nsB) =>
            {
                (ArrayOf<StatusCode> results, _) = await sut.WriteAsync(
                    Context(),
                    [
                        new WriteValue
                        {
                            NodeId = new NodeId(1, nsB),
                            AttributeId = Attributes.Value,
                            Value = new DataValue(new Variant(1))
                        }
                    ]).ConfigureAwait(false);

                Assert.That(results[0], Is.EqualTo(StatusCodes.Good));
                Assert.That(b.WriteCalls, Is.EqualTo(1));
                Assert.That(a.WriteCalls, Is.Zero);
            }).ConfigureAwait(false);
        }

        private delegate Task Scenario(
            MasterNodeManager sut,
            FakeNodeManager a,
            FakeNodeManager b,
            ushort nsA,
            ushort nsB);

        private static async Task RunAsync(Scenario scenario, FakeNodeManager? sameNamespaceAsA = null)
        {
            var fixture = new ServerFixture<StandardServer>(t => new StandardServer(t));
            try
            {
                StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
                var a = new FakeNodeManager("A", kNamespaceA);
                var b = new FakeNodeManager("B", kNamespaceB);
                IAsyncNodeManager[] managers = sameNamespaceAsA == null
                    ? [a.Object, b.Object]
                    : [a.Object, sameNamespaceAsA.Object, b.Object];
                using var sut = new MasterNodeManager(
                    server.CurrentInstance, fixture.Config, null, managers);
                NamespaceTable namespaces = server.CurrentInstance.NamespaceUris;
                a.NamespaceIndex = (ushort)namespaces.GetIndex(kNamespaceA);
                b.NamespaceIndex = (ushort)namespaces.GetIndex(kNamespaceB);
                if (sameNamespaceAsA != null)
                {
                    sameNamespaceAsA.NamespaceIndex = a.NamespaceIndex;
                }
                await scenario(sut, a, b, a.NamespaceIndex, b.NamespaceIndex).ConfigureAwait(false);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private static OperationContext Context()
        {
            return new OperationContext(new RequestHeader(), null, RequestType.Read, RequestLifetime.None);
        }

        private static ReadValueId Value(NodeId nodeId)
        {
            return new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value };
        }

        /// <summary>
        /// A node manager that owns every node of its namespace and counts its calls.
        /// </summary>
        private sealed class FakeNodeManager
        {
            public FakeNodeManager(string tag, string namespaceUri)
            {
                var mock = new Mock<IAsyncNodeManager>();
                mock.SetupGet(m => m.NamespaceUris).Returns([namespaceUri]);
                mock.Setup(m => m.GetManagerHandleAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns((NodeId nodeId, CancellationToken ct) => new ValueTask<NodeHandle?>(
                        nodeId.NamespaceIndex == NamespaceIndex ? new NodeHandle { NodeId = nodeId } : null));
                mock.Setup(m => m.ReadAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<double>(),
                        It.IsAny<ReadOnlyMemory<ReadOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext context, double maxAge, ReadOnlyMemory<ReadOperation> operations,
                        CancellationToken ct) =>
                    {
                        Interlocked.Increment(ref m_readCalls);
                        foreach (ReadOperation operation in operations.Span)
                        {
                            operation.SetResult(new DataValue(new Variant(tag)));
                        }
                        return default;
                    });
                mock.Setup(m => m.WriteAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<WriteOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext context, ReadOnlyMemory<WriteOperation> operations,
                        CancellationToken ct) =>
                    {
                        Interlocked.Increment(ref m_writeCalls);
                        foreach (WriteOperation operation in operations.Span)
                        {
                            operation.SetError(ServiceResult.Good);
                        }
                        return default;
                    });
                Object = mock.Object;
            }

            public IAsyncNodeManager Object { get; }

            public int ReadCalls => Volatile.Read(ref m_readCalls);

            public int WriteCalls => Volatile.Read(ref m_writeCalls);

            public ushort NamespaceIndex { get; set; }

            private int m_readCalls;
            private int m_writeCalls;
        }
    }
}
