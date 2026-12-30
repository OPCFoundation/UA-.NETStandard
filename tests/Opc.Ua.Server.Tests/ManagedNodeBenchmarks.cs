// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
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
    /// Measures a budgeted Read with no optional values.
    /// </summary>
    [MemoryDiagnoser]
    public class ManagedNodeBenchmarks : IAsyncDisposable
    {
        /// <summary>
        /// Builds the ordinary routed manager and its input nodes outside the measured operations.
        /// </summary>
        [GlobalSetup]
        public async Task SetupAsync()
        {
            m_fixture.SetUp();
            (ITestNodeManager manager, m_dispatcher, m_session) = m_fixture.CreateBenchmarkHost();
            var requests = new ReadValueId[NodeCount];
            for (int i = 0; i < NodeCount; i++)
            {
                BaseDataVariableState node = CreateVariable(manager, i);
                await manager.AddPredefinedNodeAsync(manager.SystemContext, node).ConfigureAwait(false);
                requests[i] = new ReadValueId { NodeId = node.NodeId, AttributeId = Attributes.Value };
            }
            m_requests = requests;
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
        [GlobalCleanup]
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
        private MasterNodeManager m_dispatcher = null!;
        private ISession m_session = null!;
        private ArrayOf<ReadValueId> m_requests;
    }
}
