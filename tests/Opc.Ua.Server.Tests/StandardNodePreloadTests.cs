// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The nodes of namespace 0 that a host creates before the server exists.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Parallelizable]
    public sealed class StandardNodePreloadTests
    {
        /// <summary>
        /// The nodes must be the same as the nodes that the server creates with its own context.
        /// </summary>
        [Test]
        public void NodesAreIndependentOfTheContext()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            SystemContext context = CreateServerLikeContext(telemetry);

            NodeStateCollection? nodes = StandardNodePreload.CreateNodes(telemetry);
            NodeStateCollection expected = new NodeStateCollection().AddOpcUa(context);

            Assert.That(nodes, Is.Not.Null);
            Assert.That(nodes!, Has.Count.EqualTo(expected.Count));
            Assert.That(Describe(context, nodes), Is.EqualTo(Describe(context, expected)));
            Assert.That(Save(context, nodes), Is.EqualTo(Save(context, expected)));
        }

        /// <summary>
        /// The thread that loads the types can be slower. Structured values need them.
        /// </summary>
        [Test]
        public void ContextOfTheNodesHasTheEncodeableTypes()
        {
            ISystemContext context = StandardNodePreload.CreateContext(NUnitTelemetryContext.Create(isServer: true));

            Assert.That(context.EncodeableFactory, Is.Not.Null);
            Assert.That(
                context.EncodeableFactory.TryGetEncodeableType(DataTypeIds.EUInformation, out _),
                Is.True);
        }

        /// <summary>
        /// Node states are mutable and must not end up in two servers.
        /// </summary>
        [Test]
        public async Task NodesAreHandedOutOnceAsync()
        {
            Assume.That(Environment.ProcessorCount, Is.GreaterThan(1));
            StandardNodePreload? preload = StandardNodePreload.Start(NUnitTelemetryContext.Create(isServer: true));

            NodeStateCollection? first = await preload!.TakeAsync(CancellationToken.None).ConfigureAwait(false);
            NodeStateCollection? second = await preload.TakeAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(first, Is.Not.Null.And.Not.Empty);
            Assert.That(second, Is.Null);
        }

        /// <summary>
        /// With two processors the thread pool starts with two threads, and the start of the server
        /// needs them.
        /// </summary>
        [Test]
        public async Task NodesAreNotCreatedOnThreadPoolThreadsAsync()
        {
            Assume.That(Environment.ProcessorCount, Is.GreaterThan(1));
            var telemetry = new ThreadRecordingTelemetry(NUnitTelemetryContext.Create(isServer: true));
            StandardNodePreload? preload = StandardNodePreload.Start(telemetry);

            _ = await preload!.TakeAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(telemetry.UsedOnThreadPoolThread, Is.Not.Empty.And.All.False);
        }

        /// <summary>
        /// Every server gets its own nodes.
        /// </summary>
        [Test]
        public async Task ServersDoNotShareNodesAsync()
        {
            Assume.That(Environment.ProcessorCount, Is.GreaterThan(1));
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            StandardNodePreload? one = StandardNodePreload.Start(telemetry);
            StandardNodePreload? other = StandardNodePreload.Start(telemetry);

            NodeStateCollection? first = await one!.TakeAsync(CancellationToken.None).ConfigureAwait(false);
            NodeStateCollection? second = await other!.TakeAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(first, Is.Not.Null);
            Assert.That(second, Is.Not.Null);
            Assert.That(new HashSet<NodeState>(first!).Overlaps(second!), Is.False);
        }

        /// <summary>
        /// Nodes that nobody took are released, and a component that has no use for them does not
        /// cause the work.
        /// </summary>
        [Test]
        public async Task NoNodesWithoutTheWorkOrAfterDiscardAsync()
        {
            Assume.That(Environment.ProcessorCount, Is.GreaterThan(1));
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            StandardNodePreload? without = StandardNodePreload.Start(telemetry, includeNodes: false);
            StandardNodePreload? discarded = StandardNodePreload.Start(telemetry);
            discarded!.Discard();

            Assert.That(await without!.TakeAsync(CancellationToken.None).ConfigureAwait(false), Is.Null);
            Assert.That(await discarded.TakeAsync(CancellationToken.None).ConfigureAwait(false), Is.Null);
        }

        /// <summary>
        /// A stopping host does not wait for the nodes.
        /// </summary>
        [Test]
        public void CancelledServerStartDoesNotWait()
        {
            var pending = new TaskCompletionSource<NodeStateCollection?>();
            var preload = new StandardNodePreload(pending.Task);
            using var stopping = new CancellationTokenSource();
            stopping.Cancel();

            Assert.That(
                async () => await preload.TakeAsync(stopping.Token).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
        }

        /// <summary>
        /// Callers on several threads all get the complete set of types.
        /// </summary>
        [Test]
        public async Task EncodeableTypesAreCompleteForConcurrentCallersAsync()
        {
            IEncodeableFactory[] factories = await Task.WhenAll(
                Enumerable.Range(0, 8).Select(_ => Task.Run(EncodeableFactory.Create))).ConfigureAwait(false);

            int count = factories[0].KnownTypeIds.Count();
            Assert.That(count, Is.GreaterThan(1000));
            Assert.That(factories.Select(factory => factory.KnownTypeIds.Count()), Is.All.EqualTo(count));
        }

        /// <summary>
        /// A context as the server has it: with other namespaces, types and a node id factory.
        /// </summary>
        private static SystemContext CreateServerLikeContext(ITelemetryContext telemetry)
        {
            var namespaceUris = new NamespaceTable();
            namespaceUris.Append("urn:test:server");
            namespaceUris.Append("urn:test:diagnostics");
            var serverUris = new StringTable();
            serverUris.Append("urn:test:server");
            return new SystemContext(telemetry)
            {
                NamespaceUris = namespaceUris,
                ServerUris = serverUris,
                TypeTable = new TypeTable(namespaceUris),
                EncodeableFactory = EncodeableFactory.Create(),
                NodeIdFactory = new FailingNodeIdFactory()
            };
        }

        /// <summary>
        /// The class, id, handle state and children of every node, in order.
        /// </summary>
        private static List<string> Describe(ISystemContext context, NodeStateCollection nodes)
        {
            var lines = new List<string>();
            var pending = new Stack<NodeState>(nodes.AsEnumerable().Reverse());
            while (pending.Count > 0)
            {
                NodeState node = pending.Pop();
                lines.Add($"{node.GetType().FullName} {node.NodeId} {node.BrowseName} {node.IsCreated} {node.ChangeMasks}" +
                    ((node as BaseVariableState)?.WrappedValue.ToString() ?? string.Empty));
                var children = new List<BaseInstanceState>();
                node.GetChildren(context, children);
                for (int ii = children.Count - 1; ii >= 0; ii--)
                {
                    pending.Push(children[ii]);
                }
            }
            return lines;
        }

        private static byte[] Save(ISystemContext context, NodeStateCollection nodes)
        {
            using var stream = new MemoryStream();
            nodes.SaveAsBinary(context, stream);
            return stream.ToArray();
        }

        /// <summary>
        /// Records the kind of the threads that create loggers.
        /// </summary>
        private sealed class ThreadRecordingTelemetry : ITelemetryContext
        {
            public ThreadRecordingTelemetry(ITelemetryContext inner)
            {
                m_inner = inner;
            }

            public ConcurrentQueue<bool> UsedOnThreadPoolThread { get; } = new();

            public ILoggerFactory LoggerFactory
            {
                get
                {
                    UsedOnThreadPoolThread.Enqueue(Thread.CurrentThread.IsThreadPoolThread);
                    return m_inner.LoggerFactory;
                }
            }

            public ActivitySource ActivitySource => m_inner.ActivitySource;

            public Meter CreateMeter()
            {
                return m_inner.CreateMeter();
            }

            public Meter CreateMeter(Assembly assembly)
            {
                return m_inner.CreateMeter(assembly);
            }

            public ActivitySource GetActivitySource(Assembly assembly)
            {
                return m_inner.GetActivitySource(assembly);
            }

            private readonly ITelemetryContext m_inner;
        }

        /// <summary>
        /// Namespace 0 has fixed ids, so creating it must not ask for one.
        /// </summary>
        private sealed class FailingNodeIdFactory : INodeIdFactory
        {
            public NodeId New(ISystemContext context, NodeState node)
            {
                throw new InvalidOperationException("Unexpected node id request.");
            }
        }
    }
}
