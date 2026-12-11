// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies monitored-item registration cleanup when the initial value read fails or throws.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    public sealed class FailedInitialReadRegressionTests
    {
        /// <summary>
        /// Verifies that fatal initial-read errors remove unaccepted items while communication errors retain
        /// monitoring.
        /// </summary>
        [TestCase(false, 0)]
        [TestCase(false, 1)]
        [TestCase(false, 2)]
        [TestCase(false, 3)]
        [TestCase(true, 0)]
        [TestCase(true, 1)]
        [TestCase(true, 2)]
        [TestCase(true, 3)]
        public async Task FatalInitialReadRemovesItemRegistrationAndCacheAsync(bool samplingGroups, int failure)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (CreateHooks manager = await CreateHooks.CreateManagerAsync(server.Object, samplingGroups)
                .ConfigureAwait(false))
            {
                manager.ReadStatus = failure switch
                {
                    0 => StatusCodes.BadAttributeIdInvalid,
                    1 => StatusCodes.BadDataEncodingInvalid,
                    2 => StatusCodes.BadDataEncodingUnsupported,
                    _ => StatusCodes.BadNoCommunication
                };
                (ServiceResult status, IMonitoredItem item) = await manager.CreateAsync().ConfigureAwait(false);
                if (failure < 3)
                {
                    Assert.That(status.StatusCode, Is.EqualTo(manager.ReadStatus));
                    Assert.That(item, Is.Null);
                    Assert.That(manager.ItemCount, Is.Zero);
                    Assert.That(manager.CreatedCount, Is.Zero);
                    Assert.That(manager.CachedNode, Is.Null);

                    manager.ReadStatus = StatusCodes.Good;
                    (ServiceResult recoveredStatus, IMonitoredItem recoveredItem) =
                        await manager.CreateAsync().ConfigureAwait(false);
                    Assert.That(recoveredStatus.StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(manager.ItemCount, Is.EqualTo(1));
                    Assert.That(manager.GetItem(recoveredItem.Id), Is.SameAs(recoveredItem));
                    Assert.That(manager.CreatedCount, Is.EqualTo(1));
                }
                else
                {
                    Assert.That(status.StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(manager.ItemCount, Is.EqualTo(1));
                    Assert.That(manager.GetItem(item.Id), Is.SameAs(item));
                    Assert.That(manager.CreatedCount, Is.EqualTo(1));
                }
            }
        }

        /// <summary>
        /// Verifies that rejecting a later item preserves an existing item and its shared component-cache entry.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedInitialReadPreservesPreviouslyRegisteredItemAsync(bool samplingGroups)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (CreateHooks manager = await CreateHooks.CreateManagerAsync(server.Object, samplingGroups)
                .ConfigureAwait(false))
            {
                (ServiceResult initialStatus, IMonitoredItem original) =
                    await manager.CreateAsync().ConfigureAwait(false);
                Assert.That(initialStatus.StatusCode, Is.EqualTo(StatusCodes.Good));
                NodeState cached = manager.CachedNode;
                manager.ReadStatus = StatusCodes.BadDataEncodingInvalid;

                (ServiceResult status, IMonitoredItem rejected) = await manager.CreateAsync().ConfigureAwait(false);
                Assert.That(status.StatusCode, Is.EqualTo(StatusCodes.BadDataEncodingInvalid));
                Assert.That(rejected, Is.Null);
                Assert.That(manager.ItemCount, Is.EqualTo(1));
                Assert.That(manager.GetItem(original.Id), Is.SameAs(original));
                Assert.That(manager.CachedNode, Is.SameAs(cached));
                Assert.That(manager.CreatedCount, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// Verifies that an initial-read exception releases partial registration and permits a later successful create.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ThrowingInitialReadAlsoRemovesTheUnacceptedItemAsync(bool samplingGroups)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (CreateHooks manager = await CreateHooks.CreateManagerAsync(server.Object, samplingGroups)
                .ConfigureAwait(false))
            {
                manager.ThrowOnRead = true;
                InvalidOperationException error = (await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await manager.CreateAsync().ConfigureAwait(false)).ConfigureAwait(false))!;
                Assert.That(error.Message, Is.EqualTo("initial read failed"));
                Assert.That(manager.ItemCount, Is.Zero);
                Assert.That(manager.CachedNode, Is.Null);
                manager.ThrowOnRead = false;
                (ServiceResult status, IMonitoredItem item) = await manager.CreateAsync().ConfigureAwait(false);
                Assert.That(status.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(manager.GetItem(item.Id), Is.SameAs(item));
            }
        }

        /// <summary>
        /// Exposes monitored-item creation and cache state with controllable initial-read failures.
        /// </summary>
        private sealed class CreateHooks : AsyncCustomNodeManager
        {
            /// <summary>
            /// Creates the manager using the selected sampling-group implementation.
            /// </summary>
            private CreateHooks(IServerInternal server, bool samplingGroups)
                : base(
                    server,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    samplingGroups ? ValueSamplingPolicy.Always : ValueSamplingPolicy.Never,
                    NullLogger.Instance,
                    "urn:tests:initial-read-cleanup")
            {
                m_node = new BaseDataVariableState(null)
                {
                    NodeId = new NodeId(1, NamespaceIndexes[0]),
                    DataType = DataTypeIds.Int32,
                    Value = 1,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                    ValueSource = VariableValueSource.Callback(OnRead)
                };
            }

            /// <summary>
            /// Creates the manager and registers the readable variable.
            /// </summary>
            public static async Task<CreateHooks> CreateManagerAsync(IServerInternal server, bool samplingGroups)
            {
                var manager = new CreateHooks(server, samplingGroups);
                await manager.AddPredefinedNodeAsync(
                    manager.SystemContext, manager.m_node, PredefinedNodeRegistration.TopLevel)
                    .ConfigureAwait(false);
                return manager;
            }

            /// <summary>
            /// Gets or sets the status returned by the variable's value-read callback.
            /// </summary>
            public StatusCode ReadStatus { get; set; }

            /// <summary>
            /// Gets or sets whether initial-value acquisition throws before the normal read.
            /// </summary>
            public bool ThrowOnRead { get; set; }

            /// <summary>
            /// Gets the number of creation callbacks raised for accepted monitored items.
            /// </summary>
            public int CreatedCount { get; private set; }

            /// <summary>
            /// Gets the number of monitored items retained in the manager's registry.
            /// </summary>
            public int ItemCount => MonitoredItems.Count;

            /// <summary>
            /// Gets the variable retained in the component cache, if any.
            /// </summary>
            public NodeState CachedNode => LookupNodeInComponentCache(
                SystemContext, new NodeHandle { NodeId = m_node.NodeId })!;

            /// <summary>
            /// Attempts to create a disabled data-change item and returns its admission result and registered instance.
            /// </summary>
            public async Task<(ServiceResult Status, IMonitoredItem Item)> CreateAsync()
            {
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
                var request = new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = m_node.NodeId, AttributeId = Attributes.Value },
                    MonitoringMode = MonitoringMode.Disabled,
                    RequestedParameters = new MonitoringParameters
                    {
                        SamplingInterval = 1000,
                        QueueSize = 1,
                        DiscardOldest = true
                    }
                };
                var errors = new List<ServiceResult> { null! };
                var filterErrors = new List<MonitoringFilterResult> { null! };
                var items = new List<IMonitoredItem> { null! };
                await this.CreateMonitoredItemsAsync(
                    context, 1, 1000, TimestampsToReturn.Both, [request],
                    errors, filterErrors, items, false, m_ids).ConfigureAwait(false);
                return (errors[0], items[0]);
            }

            /// <summary>
            /// Gets the registered item by identifier to check that prior ownership is preserved.
            /// </summary>
            public IMonitoredItem GetItem(uint id)
            {
                return MonitoredItems[id];
            }

            /// <summary>
            /// Counts creation callbacks to distinguish accepted items from rejected partial registrations.
            /// </summary>
            protected override void OnMonitoredItemCreated(
                ServerSystemContext context,
                NodeHandle handle,
                ISampledDataChangeMonitoredItem monitoredItem)
            {
                CreatedCount++;
            }

            /// <summary>
            /// Injects an initial-read exception when configured, otherwise delegates to normal value acquisition.
            /// </summary>
            protected override ValueTask<InitialValueReadResult> ReadInitialValueAsync(
                ServerSystemContext context,
                NodeHandle handle,
                ISampledDataChangeMonitoredItem monitoredItem,
                MonitoringFilter? filter,
                CancellationToken cancellationToken = default)
            {
                if (ThrowOnRead)
                {
                    throw new InvalidOperationException("initial read failed");
                }
                return base.ReadInitialValueAsync(context, handle, monitoredItem, filter, cancellationToken);
            }

            /// <summary>
            /// Returns a fixed value with the status selected for the current initial-read scenario.
            /// </summary>
            private ServiceResult OnRead(NodeCallbackContext context, BaseVariableState node, ref Variant value)
            {
                value = new Variant(1);
                return ReadStatus;
            }

            /// <summary>
            /// Supplies the readable variable shared by successful and rejected monitored-item creates.
            /// </summary>
            private readonly BaseDataVariableState m_node;

            /// <summary>
            /// Allocates distinct identifiers across repeated creation attempts.
            /// </summary>
            private readonly MonitoredItemIdFactory m_ids = new();
        }
    }
}
