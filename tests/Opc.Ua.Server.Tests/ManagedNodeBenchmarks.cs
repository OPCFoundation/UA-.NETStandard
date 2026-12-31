// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    public partial class AsyncCustomNodeManagerTests
    {
        /// <summary>
        /// Creates the same routed manager and session as the response budget tests.
        /// </summary>
        internal (ITestNodeManager Manager, MasterNodeManager Dispatcher, ISession Session) CreateBenchmarkHost()
        {
            ITestNodeManager manager = CreateManager();
            return (manager, CreateDispatcher(manager), m_mockSession.Object);
        }
    }

    /// <summary>
    /// Measures managed NodeSet indexing and a budgeted Read with no retained or optional values.
    /// </summary>
    [MemoryDiagnoser]
    public class ManagedNodeBenchmarks : IAsyncDisposable
    {
        /// <summary>
        /// Builds the ordinary routed manager and its input nodes outside the measured operations.
        /// </summary>
        [GlobalSetup(Targets = [nameof(IndexNodeSet), nameof(ReadValuesAsync)])]
        public async Task SetupAsync()
        {
            m_fixture.SetUp();
            (ITestNodeManager manager, m_dispatcher, m_session) = m_fixture.CreateBenchmarkHost();
            m_manager = manager;
            var requests = new ReadValueId[NodeCount];
            for (int i = 0; i < NodeCount; i++)
            {
                BaseDataVariableState node = CreateVariable(manager, i);
                m_nodes[i] = node;
                await manager.AddPredefinedNodeAsync(manager.SystemContext, node).ConfigureAwait(false);
                requests[i] = new ReadValueId { NodeId = node.NodeId, AttributeId = Attributes.Value };
            }
            m_requests = requests;
            m_namespaces = manager.SystemContext.NamespaceUris;
        }

        /// <summary>
        /// Measures a complete in-memory load including manager setup, node creation, activation and teardown.
        /// </summary>
        [Benchmark]
        public async Task<int> LoadAddressSpaceAsync()
        {
            var fixture = new AsyncCustomNodeManagerTests(
                AsyncCustomNodeManagerTests.AsyncCustomNodeManagerType.MonitoredNodeMonitoredItemManager);
            fixture.SetUp();
            try
            {
                (ITestNodeManager manager, MasterNodeManager dispatcher, _) = fixture.CreateBenchmarkHost();
                await using (dispatcher.ConfigureAwait(false))
                {
                    var nodes = new NodeStateCollection();
                    for (int i = 0; i < NodeCount; i++)
                    {
                        nodes.Add(CreateVariable(manager, i));
                    }
                    manager.NodesToLoad = nodes;
                    await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                        .ConfigureAwait(false);
                    return manager.PredefinedNodes.Count;
                }
            }
            finally
            {
                fixture.TearDown();
            }
        }

        /// <summary>
        /// Indexes the same materialized NodeSet in a fresh dictionary on every invocation.
        /// </summary>
        [Benchmark]
        public int IndexNodeSet()
        {
            var dictionary = new PredefinedNodeDictionary();
            foreach (NodeState node in m_nodes)
            {
                m_dispatcher.IndexManagedNode(m_manager, m_namespaces, dictionary, node);
            }
            return dictionary.Count;
        }

        /// <summary>
        /// Measures the full master-to-owner Read, including the normal response estimate.
        /// </summary>
        [Benchmark]
        public async Task<int> ReadValuesAsync()
        {
            using var context = new OperationContext(m_session, DiagnosticsMasks.None);
            context.Execution.StartResponseBudget(1024 * 1024);
            (ArrayOf<DataValue> values, _) = await m_dispatcher.ReadAsync(
                context, 0, TimestampsToReturn.Both, m_requests).ConfigureAwait(false);
            return values[NodeCount - 1].WrappedValue.GetInt32();
        }

        /// <summary>
        /// Releases the manager and its server fixture.
        /// </summary>
        [GlobalCleanup(Targets = [nameof(IndexNodeSet), nameof(ReadValuesAsync)])]
        public async ValueTask DisposeAsync()
        {
            await m_dispatcher.DisposeAsync().ConfigureAwait(false);
            m_fixture.TearDown();
            GC.SuppressFinalize(this);
        }

        private static BaseDataVariableState CreateVariable(ITestNodeManager manager, int i)
        {
            ushort ns = manager.NamespaceIndexes[0];
            var node = new BaseDataVariableState(null);
            node.CreateAsPredefinedNode(manager.SystemContext);
            node.NodeId = new NodeId((uint)i + 1, ns);
            node.BrowseName = new QualifiedName("Value", ns);
            node.DataType = DataTypeIds.Int32;
            node.ValueRank = ValueRanks.Scalar;
            node.AccessLevel = AccessLevels.CurrentRead;
            node.UserAccessLevel = AccessLevels.CurrentRead;
            node.Value = i;
            return node;
        }

        private const int NodeCount = 10000;

        private readonly AsyncCustomNodeManagerTests m_fixture =
            new(AsyncCustomNodeManagerTests.AsyncCustomNodeManagerType.MonitoredNodeMonitoredItemManager);

        private readonly NodeState[] m_nodes = new NodeState[NodeCount];
        private IAsyncNodeManager m_manager = null!;
        private MasterNodeManager m_dispatcher = null!;
        private ISession m_session = null!;
        private NamespaceTable m_namespaces = null!;
        private ArrayOf<ReadValueId> m_requests;
    }
}
