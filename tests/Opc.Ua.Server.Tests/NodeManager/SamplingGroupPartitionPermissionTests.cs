// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that cached permission verdicts and exact-source grants of items sampled from
    /// real nodes survive an adaptive split and merge of their sampling group: they keep their
    /// group-wide revalidation slots and a revocation still denies the next samples.
    /// </summary>
    /// <remarks>
    /// The verdicts are keyed on the process-wide role permissions version that concurrent
    /// tests move, so the fixture does not run in parallel with them.
    /// </remarks>
    [TestFixture]
    [Category("NodeManager")]
    [Category("SamplingGroup")]
    [NonParallelizable]
    public sealed class SamplingGroupPartitionPermissionTests
    {
        /// <summary>Sampling interval in milliseconds.</summary>
        private const double kInterval = 100;

        /// <summary>The cycles between two scheduled revalidations of an item: 1000 ms / 100 ms.</summary>
        private const int kStride = 10;

        private const int kItems = 64;

        /// <summary>
        /// Slow reads split the group, fast reads merge it again, and a revocation after both
        /// denies the samples of every item. Every item is revalidated in its group-wide slot
        /// throughout, and is not revalidated between its slots.
        /// </summary>
        [Test]
        public async Task GrantsKeepTheirSlotsAcrossSplitAndMergeAndRevocationDeniesAsync()
        {
            await using var harness = new Harness();
            await harness.StartAsync().ConfigureAwait(false);
            await harness.Done.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);

            int split = harness.SplitCycle;
            int merged = harness.MergeCycle;
            int revoked = harness.RevokeCycle;
            TestContext.Out.WriteLine($"split at cycle {split}, merged at {merged}, revoked at {revoked}");
            Assert.That(split, Is.GreaterThan(0), "the group was split");
            Assert.That(merged, Is.GreaterThan(split), "the group was merged");
            Assert.That(revoked, Is.GreaterThan(merged));

            int extra = 0;
            int cached = 0;
            for (int item = 0; item < kItems; item++)
            {
                HashSet<int> validated = harness.ValidatedCycles(item);
                for (int cycle = 1; cycle < revoked; cycle++)
                {
                    bool due = cycle % kStride == item % kStride;
                    if (due)
                    {
                        Assert.That(validated, Does.Contain(cycle), $"item {item} missed its slot in cycle {cycle}");
                    }
                    else if (validated.Contains(cycle))
                    {
                        extra++;
                    }
                    else
                    {
                        cached++;
                    }
                }

                for (int cycle = 0; cycle < revoked; cycle++)
                {
                    Assert.That(harness.Status(item, cycle), Is.EqualTo(StatusCodes.Good), $"item {item}, cycle {cycle}");
                }

                for (int cycle = revoked + 1; cycle <= revoked + 2; cycle++)
                {
                    Assert.That(
                        harness.Status(item, cycle),
                        Is.EqualTo(StatusCodes.BadUserAccessDenied),
                        $"item {item}, cycle {cycle} after the revocation");
                }
            }

            // the split and the merge carry the verdicts over instead of revalidating every item.
            TestContext.Out.WriteLine($"{cached} cached and {extra} unscheduled validations between the slots");
            Assert.That(extra, Is.LessThan((extra + cached) / 10));
        }

        /// <summary>
        /// Drives a sampling group of items on real nodes of one manager, with an anonymous
        /// subscriber, through the phases of the test from inside its reads.
        /// </summary>
        private sealed class Harness : IAsyncDisposable
        {
            public Harness()
            {
                m_server = DeterministicServerMock.Create(out m_queues);
                m_owner = new PhasedNodeManager(
                    m_server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    NullLogger.Instance,
                    this,
                    DeterministicServerMock.TestNamespaceUri);

                var identity = new Mock<IUserIdentity>();
                identity.SetupGet(value => value.GrantedRoleIds).Returns([ObjectIds.WellKnownRole_Anonymous]);
                m_identity = identity.Object;
                var endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.SignAndEncrypt };
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(new NodeId(1));
                session.SetupGet(value => value.EffectiveIdentity).Returns(m_identity);
                session.SetupGet(value => value.SecureChannelId).Returns("sample-channel");
                session.SetupGet(value => value.EndpointDescription).Returns(endpoint);
                session.SetupGet(value => value.PreferredLocales).Returns([]);
                session.Setup(value => value.CaptureIdentityRefreshSnapshot())
                    .Returns(() => new IdentityRefreshSnapshot(m_identity, 0));
                m_session = session.Object;

                for (int ii = 0; ii < kItems; ii++)
                {
                    int index = ii;
                    var node = new BaseDataVariableState(null)
                    {
                        NodeId = new NodeId("Sampled" + ii, m_owner.NamespaceIndex),
                        BrowseName = new QualifiedName("Sampled" + ii, m_owner.NamespaceIndex),
                        DataType = DataTypeIds.Int32,
                        AccessLevel = AccessLevels.CurrentRead,
                        UserAccessLevel = AccessLevels.CurrentRead,
                        Value = ii
                    };
                    m_nodes[ii] = node;
                    m_indexes[node.NodeId] = ii;
                    m_statuses[ii] = [];
                    m_validated[ii] = [];
                    var handle = new NodeHandle(node.NodeId, node);

                    var item = new Mock<ISampledDataChangeMonitoredItem>();
                    item.SetupGet(m => m.Id).Returns((uint)(ii + 1));
                    item.SetupGet(m => m.MonitoredItemType).Returns(MonitoredItemTypeMask.DataChange);
                    item.SetupGet(m => m.MonitoringMode).Returns(MonitoringMode.Reporting);
                    item.SetupGet(m => m.SamplingInterval).Returns(kInterval);
                    item.SetupGet(m => m.Session).Returns(m_session);
                    item.SetupGet(m => m.EffectiveIdentity).Returns(m_identity);
                    item.SetupGet(m => m.ManagerHandle).Returns(handle);
                    item.SetupGet(m => m.NodeId).Returns(node.NodeId);
                    item.SetupGet(m => m.AttributeId).Returns(Attributes.Value);
                    item.Setup(m => m.GetReadValueId()).Returns(() => new ReadValueId
                    {
                        NodeId = node.NodeId,
                        AttributeId = Attributes.Value
                    });
                    item.Setup(m => m.QueueValue(in It.Ref<DataValue>.IsAny, It.IsAny<ServiceResult?>()))
                        .Callback(new QueueValueCallback((in DataValue value, ServiceResult? _) =>
                        {
                            lock (m_lock)
                            {
                                m_statuses[index][m_reads[index] - 1] = value.StatusCode;
                            }
                        }));
                    m_items[ii] = item;
                }
            }

            /// <summary>Completes a few cycles after the revocation.</summary>
            public Task Done => m_done.Task;

            public int SplitCycle { get; private set; } = -1;

            public int MergeCycle { get; private set; } = -1;

            public int RevokeCycle { get; private set; } = -1;

            public async Task StartAsync()
            {
                foreach (BaseDataVariableState node in m_nodes)
                {
                    await m_owner.AddNodeAsync(m_owner.SystemContext, NodeId.Null, node).ConfigureAwait(false);
                }

                m_context = new OperationContext(
                    new RequestHeader(), null!, RequestType.CreateMonitoredItems, RequestLifetime.None, m_session);
                m_group = new SamplingGroup(
                    m_server.Object,
                    m_owner,
                    [new SamplingRateGroup((int)kInterval, (int)kInterval, 4)],
                    m_context,
                    kInterval,
                    savedOwnerIdentity: m_identity)
                {
                    MinPartitionSize = 16,
                    MaxPartitions = 4
                };

                // the initial values count as queued, so every read is a cycle of the loop.
                foreach (Mock<ISampledDataChangeMonitoredItem> item in m_items)
                {
                    Assert.That(m_group.StartMonitoring(
                        m_context, item.Object, m_identity, initialValueQueued: true), Is.True);
                }
                Assert.That(m_group.ApplyChanges(), Is.False);
            }

            public HashSet<int> ValidatedCycles(int item)
            {
                lock (m_lock)
                {
                    return [.. m_validated[item]];
                }
            }

            public StatusCode? Status(int item, int cycle)
            {
                lock (m_lock)
                {
                    return m_statuses[item].TryGetValue(cycle, out StatusCode status) ? status : null;
                }
            }

            /// <summary>
            /// Counts the read of the items and advances the phases: reads are slow until the
            /// group was split for two revalidation periods, then fast until it was merged for
            /// two more, then the read permission of every node is revoked.
            /// </summary>
            /// <returns>How long the read takes.</returns>
            public TimeSpan OnRead(ArrayOf<ReadValueId> nodesToRead)
            {
                int cycle;
                lock (m_lock)
                {
                    cycle = m_reads[m_indexes[nodesToRead[0].NodeId]];
                    for (int ii = 0; ii < nodesToRead.Count; ii++)
                    {
                        m_reads[m_indexes[nodesToRead[ii].NodeId]]++;
                    }

                    if (SplitCycle < 0)
                    {
                        if (nodesToRead.Count < kItems)
                        {
                            SplitCycle = cycle;
                        }
                    }
                    else if (MergeCycle < 0)
                    {
                        if (nodesToRead.Count == kItems)
                        {
                            MergeCycle = cycle;
                        }
                    }
                    else if (RevokeCycle < 0)
                    {
                        if (cycle >= MergeCycle + 2 * kStride)
                        {
                            RevokeCycle = cycle;
                        }
                    }
                    else if (cycle > RevokeCycle + 2)
                    {
                        m_done.TrySetResult(true);
                    }
                }

                if (RevokeCycle == cycle)
                {
                    foreach (BaseDataVariableState node in m_nodes)
                    {
                        node.RolePermissions =
                        [
                            new RolePermissionType
                            {
                                RoleId = ObjectIds.WellKnownRole_Operator,
                                Permissions = (uint)PermissionType.Read
                            }
                        ];
                    }
                }

                // a read of all items takes 150 % of the interval until the group was split
                // for two revalidation periods.
                bool slow = SplitCycle < 0 || cycle < SplitCycle + 2 * kStride;
                return slow ? TimeSpan.FromMilliseconds(1.5 * kInterval * nodesToRead.Count / kItems) : TimeSpan.Zero;
            }

            /// <summary>
            /// Records the cycle in which the role permissions of an item were validated.
            /// </summary>
            public void OnRoleCheck(NodeId nodeId)
            {
                lock (m_lock)
                {
                    if (m_indexes.TryGetValue(nodeId, out int index))
                    {
                        m_validated[index].Add(m_reads[index] - 1);
                    }
                }
            }

            /// <inheritdoc/>
            public async ValueTask DisposeAsync()
            {
                m_group?.Dispose();
                m_context?.Dispose();
                m_owner.Dispose();
                await m_owner.DisposeAsync().ConfigureAwait(false);
                m_queues.Dispose();
            }

            private delegate void QueueValueCallback(in DataValue value, ServiceResult? error);

            private readonly Mock<IServerInternal> m_server;
            private readonly MonitoredItemQueueFactory m_queues;
            private readonly PhasedNodeManager m_owner;
            private readonly IUserIdentity m_identity;
            private readonly ISession m_session;
            private readonly BaseDataVariableState[] m_nodes = new BaseDataVariableState[kItems];
            private readonly Mock<ISampledDataChangeMonitoredItem>[] m_items = new Mock<ISampledDataChangeMonitoredItem>[kItems];
            private readonly Dictionary<NodeId, int> m_indexes = [];
            private readonly int[] m_reads = new int[kItems];
            private readonly Dictionary<int, StatusCode>[] m_statuses = new Dictionary<int, StatusCode>[kItems];
            private readonly HashSet<int>[] m_validated = new HashSet<int>[kItems];
            private readonly Lock m_lock = new();
            private readonly TaskCompletionSource<bool> m_done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private OperationContext? m_context;
            private SamplingGroup? m_group;
        }

        /// <summary>
        /// A real node manager whose reads take the time the harness decides and whose role
        /// permission checks are recorded.
        /// </summary>
        private sealed class PhasedNodeManager : AsyncCustomNodeManager
        {
            public PhasedNodeManager(
                IServerInternal server,
                ApplicationConfiguration configuration,
                ILogger logger,
                Harness harness,
                params string[] namespaceUris)
                : base(server, configuration, logger, namespaceUris)
            {
                m_harness = harness;
            }

            /// <inheritdoc/>
            public override async ValueTask ReadAsync(
                OperationContext context,
                double maxAge,
                ArrayOf<ReadValueId> nodesToRead,
                NodeOperationState[] states,
                IList<DataValue> values,
                IList<ServiceResult> errors,
                CancellationToken cancellationToken = default)
            {
                TimeSpan delay = m_harness.OnRead(nodesToRead);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                await base.ReadAsync(context, maxAge, nodesToRead, states, values, errors, cancellationToken)
                    .ConfigureAwait(false);
            }

            /// <inheritdoc/>
            public override ValueTask<ServiceResult> ValidateRolePermissionsAsync(
                OperationContext operationContext,
                NodeId nodeId,
                PermissionType requestedPermission,
                CancellationToken cancellationToken = default)
            {
                m_harness.OnRoleCheck(nodeId);
                return base.ValidateRolePermissionsAsync(operationContext, nodeId, requestedPermission, cancellationToken);
            }

            private readonly Harness m_harness;
        }
    }
}
