// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// The data-change monitored items of one CreateMonitoredItems request are created and
    /// committed in stages, with the monitored-item semaphore taken once per stage instead of
    /// twice per item.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    public sealed class BatchedMonitoredItemCreateTests
    {
        private const int kItems = 3;

        /// <summary>The order of a batched request: every initial read, then every commit.</summary>
        private static readonly string[] s_batchedStages =
        [
            "read 0 (free)", "read 1 (free)", "read 2 (free)",
            "created 0 (held)", "created 1 (held)", "created 2 (held)"
        ];

        /// <summary>The order of per-item creation: each item is read and committed in turn.</summary>
        private static readonly string[] s_perItemStages =
        [
            "read 0 (free)", "created 0 (held)",
            "read 1 (free)", "created 1 (held)",
            "read 2 (free)", "created 2 (held)"
        ];

        /// <summary>
        /// Every item is created before any initial value is read, every initial value is read
        /// without the semaphore, and every item is committed under one acquisition.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task RequestCreatesAllItemsBeforeCommittingAnyAsync(bool samplingGroups)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (BatchHooks manager = await BatchHooks.CreateManagerAsync(server.Object, samplingGroups)
                .ConfigureAwait(false))
            {
                (ServiceResult[] status, IMonitoredItem[] items) = await manager.CreateAsync().ConfigureAwait(false);

                Assert.That(status.Select(s => s.StatusCode), Is.All.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(items, Has.None.Null);
                Assert.That(manager.ItemCount, Is.EqualTo(kItems));
                Assert.That(manager.Events, Is.EqualTo(s_batchedStages));
            }
        }

        /// <summary>
        /// An item whose initial value fails creation is deleted at commit while the other items
        /// of the request are committed.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedInitialReadDeletesOnlyThatItemAsync(bool samplingGroups)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (BatchHooks manager = await BatchHooks.CreateManagerAsync(server.Object, samplingGroups)
                .ConfigureAwait(false))
            {
                manager.ReadStatus[1] = StatusCodes.BadDataEncodingInvalid;

                (ServiceResult[] status, IMonitoredItem[] items) = await manager.CreateAsync().ConfigureAwait(false);

                Assert.That(status[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(status[1].StatusCode, Is.EqualTo(StatusCodes.BadDataEncodingInvalid));
                Assert.That(status[2].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(items[1], Is.Null);
                Assert.That(manager.ItemCount, Is.EqualTo(2));
                Assert.That(manager.GetItem(items[0].Id), Is.SameAs(items[0]));
                Assert.That(manager.GetItem(items[2].Id), Is.SameAs(items[2]));
                Assert.That(manager.CachedNode(1), Is.Null);
            }
        }

        /// <summary>
        /// An initial read that throws deletes every item of the request that was not committed,
        /// and a later request succeeds.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ThrowingInitialReadDeletesEveryUncommittedItemAsync(bool samplingGroups)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (BatchHooks manager = await BatchHooks.CreateManagerAsync(server.Object, samplingGroups)
                .ConfigureAwait(false))
            {
                manager.ThrowOnRead = 1;
                InvalidOperationException error = (await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await manager.CreateAsync().ConfigureAwait(false)).ConfigureAwait(false))!;

                Assert.That(error.Message, Is.EqualTo("initial read failed"));
                Assert.That(manager.ItemCount, Is.Zero);
                Assert.That(manager.CreatedCount, Is.Zero);
                for (int ii = 0; ii < kItems; ii++)
                {
                    Assert.That(manager.CachedNode(ii), Is.Null);
                }

                manager.ThrowOnRead = -1;
                (ServiceResult[] status, _) = await manager.CreateAsync().ConfigureAwait(false);
                Assert.That(status.Select(s => s.StatusCode), Is.All.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(manager.ItemCount, Is.EqualTo(kItems));
            }
        }

        /// <summary>
        /// A commit that throws keeps the items committed before it, and their results are
        /// published so the caller adopts them; the items after it are deleted.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ThrowingCommitPublishesTheItemsCommittedBeforeItAsync(bool samplingGroups)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (BatchHooks manager = await BatchHooks.CreateManagerAsync(server.Object, samplingGroups)
                .ConfigureAwait(false))
            {
                manager.ThrowOnCreated = 1;
                InvalidOperationException error = (await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await manager.CreateAsync().ConfigureAwait(false)).ConfigureAwait(false))!;

                Assert.That(error.Message, Is.EqualTo("commit failed"));
                IMonitoredItem?[] items = manager.LastItems;
                Assert.That(items[0], Is.Not.Null);
                Assert.That(manager.LastErrors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(manager.GetItem(items[0]!.Id), Is.SameAs(items[0]));
                Assert.That(items[1], Is.Null);
                Assert.That(items[2], Is.Null);
                Assert.That(manager.ItemCount, Is.EqualTo(1));
                Assert.That(manager.CachedNode(1), Is.Null);
                Assert.That(manager.CachedNode(2), Is.Null);
            }
        }

        /// <summary>
        /// Cancellation during the initial reads deletes every item of the request that was not
        /// committed.
        /// </summary>
        [Test]
        public async Task CancellationDuringInitialReadsDeletesEveryUncommittedItemAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (BatchHooks manager = await BatchHooks.CreateManagerAsync(server.Object, false)
                .ConfigureAwait(false))
            using (var cts = new CancellationTokenSource())
            {
                manager.CancelOnRead = (1, cts);

                await Assert.CatchAsync<OperationCanceledException>(() => manager.CreateAsync(cts.Token))
                    .ConfigureAwait(false);

                Assert.That(manager.ItemCount, Is.Zero);
                Assert.That(manager.CreatedCount, Is.Zero);
            }
        }

        /// <summary>
        /// A node manager that overrides the per-item create keeps creating every item through it.
        /// </summary>
        [Test]
        public async Task OverriddenPerItemCreateIsCalledForEveryItemAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (BatchHooks manager = await BatchHooks.CreateManagerAsync(server.Object, false, overridePerItem: true)
                .ConfigureAwait(false))
            {
                (ServiceResult[] status, IMonitoredItem[] items) = await manager.CreateAsync().ConfigureAwait(false);

                Assert.That(status.Select(s => s.StatusCode), Is.All.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(items, Has.None.Null);
                Assert.That(manager.PerItemCreates, Is.EqualTo(kItems));
                Assert.That(manager.Events, Is.EqualTo(s_perItemStages));
            }
        }

        /// <summary>
        /// Exposes the creation stages of three variables to the test.
        /// </summary>
        private class BatchHooks : AsyncCustomNodeManager
        {
            protected BatchHooks(IServerInternal server, bool samplingGroups)
                : base(
                    server.AsNodeProviderContext(),
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    samplingGroups ? ValueSamplingPolicy.Always : ValueSamplingPolicy.Never,
                    NullLogger.Instance,
                    "urn:tests:batched-create")
            {
                for (int ii = 0; ii < kItems; ii++)
                {
                    int index = ii;
                    m_nodes[ii] = new BaseDataVariableState(null)
                    {
                        NodeId = new NodeId((uint)ii + 1, NamespaceIndexes[0]),
                        DataType = DataTypeIds.Int32,
                        Value = ii,
                        AccessLevel = AccessLevels.CurrentRead,
                        UserAccessLevel = AccessLevels.CurrentRead,
                        ValueSource = VariableValueSource.Callback(
                            (NodeCallbackContext context, BaseVariableState node, ref Variant value) =>
                            {
                                value = new Variant(index);
                                return ReadStatus[index];
                            })
                    };
                    ReadStatus[ii] = StatusCodes.Good;
                }
            }

            public static async Task<BatchHooks> CreateManagerAsync(
                IServerInternal server,
                bool samplingGroups,
                bool overridePerItem = false)
            {
                BatchHooks manager = overridePerItem
                    ? new PerItemHooks(server, samplingGroups)
                    : new BatchHooks(server, samplingGroups);
                foreach (BaseDataVariableState node in manager.m_nodes)
                {
                    await manager.AddressSpace.AddNodeAsync(
                        node, new AddNodeOptions { EmitModelChange = false })
                        .ConfigureAwait(false);
                }
                return manager;
            }

            /// <summary>The status of the value read of each variable.</summary>
            public StatusCode[] ReadStatus { get; } = new StatusCode[kItems];

            /// <summary>The variable whose initial read throws, or -1.</summary>
            public int ThrowOnRead { get; set; } = -1;

            /// <summary>The variable whose creation callback throws, or -1.</summary>
            public int ThrowOnCreated { get; set; } = -1;

            /// <summary>The results of the last request, also when it threw.</summary>
            public ServiceResult[] LastErrors { get; private set; } = [];

            /// <summary>The items of the last request, also when it threw.</summary>
            public IMonitoredItem?[] LastItems { get; private set; } = [];

            /// <summary>The variable whose initial read cancels the request.</summary>
            public (int Index, CancellationTokenSource Source)? CancelOnRead { get; set; }

            /// <summary>The initial reads and creation callbacks with the state of the semaphore.</summary>
            public List<string> Events { get; } = [];

            public int CreatedCount { get; private set; }

            public int PerItemCreates { get; protected set; }

            public int ItemCount => MonitoredItems.Count;

            public IMonitoredItem GetItem(uint id)
            {
                return MonitoredItems[id];
            }

            public NodeState? CachedNode(int index)
            {
                return LookupNodeInComponentCache(SystemContext, new NodeHandle { NodeId = m_nodes[index].NodeId });
            }

            /// <summary>
            /// Creates one data-change item per variable in one request.
            /// </summary>
            public async Task<(ServiceResult[] Status, IMonitoredItem[] Items)> CreateAsync(
                CancellationToken cancellationToken = default)
            {
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
                var requests = new MonitoredItemCreateRequest[kItems];
                for (int ii = 0; ii < kItems; ii++)
                {
                    requests[ii] = new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = new ReadValueId { NodeId = m_nodes[ii].NodeId, AttributeId = Attributes.Value },
                        MonitoringMode = MonitoringMode.Disabled,
                        RequestedParameters = new MonitoringParameters
                        {
                            SamplingInterval = 1000,
                            QueueSize = 1,
                            DiscardOldest = true
                        }
                    };
                }
                var errors = new List<ServiceResult>(new ServiceResult[kItems]);
                var filterErrors = new List<MonitoringFilterResult>(new MonitoringFilterResult[kItems]);
                var items = new List<IMonitoredItem>(new IMonitoredItem[kItems]);
                Events.Clear();
                try
                {
                    await this.CreateMonitoredItemsAsync(
                        context, 1, 1000, TimestampsToReturn.Both, requests,
                        errors, filterErrors, items, false, m_ids, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    LastErrors = [.. errors];
                    LastItems = [.. items];
                }
                return (errors.ToArray(), items.ToArray());
            }

            protected override void OnMonitoredItemCreated(
                ServerSystemContext context,
                NodeHandle handle,
                ISampledDataChangeMonitoredItem monitoredItem)
            {
                int index = IndexOf(handle.NodeId);
                Events.Add($"created {index} ({SemaphoreState})");
                if (index == ThrowOnCreated)
                {
                    throw new InvalidOperationException("commit failed");
                }
                CreatedCount++;
            }

            protected override ValueTask<InitialValueReadResult> ReadInitialValueAsync(
                ServerSystemContext context,
                NodeHandle handle,
                ISampledDataChangeMonitoredItem monitoredItem,
                MonitoringFilter? filter,
                CancellationToken cancellationToken = default)
            {
                int index = IndexOf(handle.NodeId);
                Events.Add($"read {index} ({SemaphoreState})");
                if (index == ThrowOnRead)
                {
                    throw new InvalidOperationException("initial read failed");
                }
                if (CancelOnRead is { } cancel && cancel.Index == index)
                {
                    cancel.Source.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return base.ReadInitialValueAsync(context, handle, monitoredItem, filter, cancellationToken);
            }

            private string SemaphoreState => m_monitoredItemSemaphore.CurrentCount == 0 ? "held" : "free";

            private int IndexOf(NodeId nodeId)
            {
                return Array.FindIndex(m_nodes, node => node.NodeId == nodeId);
            }

            private readonly BaseDataVariableState[] m_nodes = new BaseDataVariableState[kItems];
            private readonly MonitoredItemIdFactory m_ids = new();
        }

        /// <summary>
        /// Overrides the per-item create, which opts the manager out of batched creation.
        /// </summary>
        private sealed class PerItemHooks : BatchHooks
        {
            public PerItemHooks(IServerInternal server, bool samplingGroups)
                : base(server, samplingGroups)
            {
            }

            protected override ValueTask<(ServiceResult error, MonitoringFilterResult? filterResult, IMonitoredItem? monitoredItem)> CreateMonitoredItemAsync(
                ServerSystemContext context,
                NodeHandle handle,
                uint subscriptionId,
                double publishingInterval,
                DiagnosticsMasks diagnosticsMasks,
                TimestampsToReturn timestampsToReturn,
                MonitoredItemCreateRequest itemToCreate,
                bool createDurable,
                MonitoredItemIdFactory monitoredItemId,
                CancellationToken cancellationToken = default)
            {
                PerItemCreates++;
                return base.CreateMonitoredItemAsync(
                    context,
                    handle,
                    subscriptionId,
                    publishingInterval,
                    diagnosticsMasks,
                    timestampsToReturn,
                    itemToCreate,
                    createDurable,
                    monitoredItemId,
                    cancellationToken);
            }
        }
    }
}
