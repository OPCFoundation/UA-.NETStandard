// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that a sampled Bad_NodeIdUnknown produced by a real NodeManager read
    /// does not permanently block a MonitoredItem queue, mirroring the read loop that
    /// <see cref="SamplingGroup"/> runs for sampled data change items.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("MonitoredItem")]
    [Parallelizable]
    public sealed class SampledBadNodeIdUnknownRecoveryTests
    {
        [Test]
        public async Task TransientBadNodeIdUnknownSampleRecoversToTheNextGoodValueAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(
                out MonitoredItemQueueFactory queueFactory);
            using (queueFactory)
            {
                var logger = new Mock<ILogger>();
                using var manager = new UnresolvableNodeManager(
                    server.Object,
                    CreateConfiguration(),
                    logger.Object);
                NodeId nodeId = manager.UnresolvableNodeId;
                using DataChangeMonitoredItem item = CreateMonitoredItem(server.Object, manager, nodeId);

                manager.NodeIsResolvable = false;
                (DataValue badValue, ServiceResult badError) =
                    await SampleAsync(manager, nodeId).ConfigureAwait(false);
                item.AsData().QueueValue(badValue, badError);

                manager.NodeIsResolvable = true;
                (DataValue goodValue, ServiceResult goodError) =
                    await SampleAsync(manager, nodeId).ConfigureAwait(false);
                item.AsData().QueueValue(goodValue, goodError);

                var notifications = new Queue<MonitoredItemNotification>();
                var diagnostics = new Queue<DiagnosticInfo>();
                bool more = item.AsData().Publish(
                    new OperationContext(item),
                    notifications,
                    diagnostics,
                    10,
                    logger.Object);

                Assert.Multiple(() =>
                {
                    Assert.That(
                        badError.StatusCode.Code,
                        Is.EqualTo(StatusCodes.BadNodeIdUnknown),
                        "the node manager read must produce the sampled bad status");
                    Assert.That(
                        ServiceResult.IsGood(goodError),
                        Is.True,
                        "the recovered read must succeed");
                    Assert.That(
                        goodValue.WrappedValue,
                        Is.EqualTo(new Variant(42)),
                        "the recovered read must return the node value");
                    Assert.That(((IMonitoredItemGenerationBinding)item).IsDeleted, Is.False);
                    Assert.That(notifications, Has.Count.EqualTo(1));
                    Assert.That(
                        notifications.Peek().Value.StatusCode.Code,
                        Is.EqualTo(StatusCodes.Good),
                        "published status");
                    Assert.That(
                        notifications.Peek().Value.WrappedValue,
                        Is.EqualTo(new Variant(42)));
                    Assert.That(more, Is.False);
                });
            }
        }

        /// <summary>
        /// Runs the same read and queue sequence that SamplingGroup performs per sample.
        /// </summary>
        private static async Task<(DataValue Value, ServiceResult Error)> SampleAsync(
            UnresolvableNodeManager manager,
            NodeId nodeId)
        {
            ArrayOf<ReadValueId> nodesToRead =
            [
                new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }
            ];
            var values = new List<DataValue> { default };
            var errors = new List<ServiceResult> { null! };

            await manager.ReadAsync(
                new OperationContext(
                    new RequestHeader(),
                    null,
                    RequestType.Read,
                    RequestLifetime.None),
                0,
                nodesToRead,
                values,
                errors).ConfigureAwait(false);

            return (values[0], errors[0]);
        }

        private static ApplicationConfiguration CreateConfiguration()
        {
            return new ApplicationConfiguration
            {
                ServerConfiguration = new ServerConfiguration
                {
                    MaxNotificationQueueSize = 100,
                    AvailableSamplingRates = []
                }
            };
        }

        private static DataChangeMonitoredItem CreateMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeId nodeId)
        {
            return new DataChangeMonitoredItem(
                server,
                nodeManager,
                new NodeHandle(),
                subscriptionId: 1,
                id: 2,
                itemToMonitor: new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = Attributes.Value
                },
                diagnosticsMasks: DiagnosticsMasks.None,
                timestampsToReturn: TimestampsToReturn.Both,
                monitoringMode: MonitoringMode.Reporting,
                clientHandle: 3,
                originalFilter: null,
                filterToUse: null,
                range: null,
                samplingInterval: 0,
                queueSize: 1,
                discardOldest: true,
                sourceSamplingInterval: 0);
        }

        /// <summary>
        /// A NodeManager whose node resolves through the unvalidated handle path, so a
        /// read reports Bad_NodeIdUnknown while the node cannot be resolved.
        /// </summary>
        private sealed class UnresolvableNodeManager : AsyncCustomNodeManager
        {
            public UnresolvableNodeManager(
                IServerInternal server,
                ApplicationConfiguration configuration,
                ILogger logger)
                : base(server.AsNodeProviderContext(), configuration, ValueSamplingPolicy.Never, logger, DeterministicServerMock.TestNamespaceUri)
            {
                UnresolvableNodeId = new NodeId("Sampled", NamespaceIndex);
                m_node = new BaseDataVariableState(null);
                m_node.CreateAsPredefinedNode(SystemContext);
                m_node.NodeId = UnresolvableNodeId;
                m_node.BrowseName = new QualifiedName("Sampled", NamespaceIndex);
                m_node.DisplayName = new LocalizedText("Sampled");
                m_node.DataType = DataTypeIds.Int32;
                m_node.ValueRank = ValueRanks.Scalar;
                m_node.Value = 42;
            }

            public NodeId UnresolvableNodeId { get; }

            public bool NodeIsResolvable { get; set; }

            protected override ValueTask<NodeHandle> GetManagerHandleAsync(
                ServerSystemContext context,
                NodeId nodeId,
                IDictionary<NodeId, NodeState> cache,
                CancellationToken cancellationToken = default)
            {
                if (!IsNodeIdInNamespace(nodeId) || nodeId != UnresolvableNodeId)
                {
                    return new ValueTask<NodeHandle>((NodeHandle)null!);
                }

                // Report an unvalidated handle so the read has to resolve the node,
                // exactly like a NodeManager that serves component paths.
                return new ValueTask<NodeHandle>(
                    new NodeHandle { NodeId = nodeId, Node = null!, Validated = false });
            }

            protected override ValueTask<NodeState> ValidateNodeAsync(
                ServerSystemContext context,
                NodeHandle handle,
                IDictionary<NodeId, NodeState> cache,
                CancellationToken cancellationToken = default)
            {
                if (!NodeIsResolvable)
                {
                    return new ValueTask<NodeState>((NodeState)null!);
                }

                handle.Node = m_node;
                handle.Validated = true;
                return new ValueTask<NodeState>(m_node);
            }

            private readonly BaseDataVariableState m_node;
        }
    }
}
