// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Opc.Ua.Server.Tests
{
    public partial class SubscriptionTests
    {
        /// <summary>
        /// Registers real reporting items with distinct unflagged variables and a shared owner.
        /// </summary>
        internal async Task<(Subscription, DataChangeMonitoredItem[], OperationContext, MonitoredItemQueueFactory)>
            CreatePublishBenchmarkAsync(int count, FakeTimeProvider clock)
        {
            MonitoredItemQueueFactory factory = ConfigureBudgetQueues();
            Subscription subscription = CreateRuntimeSubscription(100, 0, clock);
            IAsyncNodeManager owner = Mock.Of<IAsyncNodeManager>();
            var items = new DataChangeMonitoredItem[count];
            for (int i = 0; i < items.Length; i++)
            {
                uint id = (uint)i + 1;
                var variable = new BaseDataVariableState(null) { NodeId = new NodeId(id, 2) };
                items[i] = new DataChangeMonitoredItem(
                    m_serverMock.Object, owner, new NodeHandle { Node = variable }, subscription.Id, id,
                    new ReadValueId { NodeId = variable.NodeId, AttributeId = Attributes.Value },
                    DiagnosticsMasks.None, TimestampsToReturn.Both, MonitoringMode.Reporting, id,
                    null, null, null, 0, 1, true, 0, timeProvider: clock);
            }
            await RegisterMonitoredItemsAsync(subscription, items).ConfigureAwait(false);
            return (subscription, items, BudgetContext(16 * 1024 * 1024), factory);
        }
    }

    /// <summary>
    /// Measures one binary-budgeted Publish of a ready value per unflagged variable.
    /// </summary>
    [MemoryDiagnoser]
    public class PublishResponseBudgetBenchmarks : IDisposable
    {
        /// <summary>
        /// The number of reporting items in the subscription.
        /// </summary>
        [Params(1000, 50000)]
        public int ItemCount { get; set; }

        /// <summary>
        /// Creates a subscription with no optional inline payloads.
        /// </summary>
        [GlobalSetup]
        public async Task SetupAsync()
        {
            m_fixture.SetUp();
            (m_subscription, m_items, m_context, m_factory) =
                await m_fixture.CreatePublishBenchmarkAsync(ItemCount, m_clock).ConfigureAwait(false);
        }

        /// <summary>
        /// Queueing and promoting the samples are outside the timed Publish.
        /// </summary>
        [IterationSetup]
        public void QueueSamples()
        {
            var sample = new DataValue(Variant.From(++m_sample));
            foreach (DataChangeMonitoredItem item in m_items)
            {
                item.QueueValue(sample, null);
            }
            m_clock.Advance(TimeSpan.FromMilliseconds(101));
            if (m_subscription.PublishTimerExpired() != PublishingState.NotificationsAvailable)
            {
                throw new InvalidOperationException("No notifications ready for Publish.");
            }
        }

        /// <summary>
        /// Publishes the ready items and retains the lease until the iteration completes.
        /// </summary>
        [Benchmark]
        public NotificationMessage PublishUnflaggedValues()
        {
            return m_subscription.AsPipeline().Publish(m_context, out _, out _, out m_lease)!;
        }

        /// <summary>
        /// Checks that every item was delivered, then releases the response and queue references.
        /// </summary>
        [IterationCleanup]
        public void Acknowledge()
        {
            NotificationMessage message = m_lease!.Message;
            if (!message.NotificationData[0].TryGetValue(out DataChangeNotification? data) ||
                data.MonitoredItems.Count != ItemCount)
            {
                throw new InvalidOperationException("Publish did not include every monitored item.");
            }
            m_subscription.Acknowledge(m_context, message.SequenceNumber);
            m_lease.Release();
            m_lease = null;
        }

        /// <summary>
        /// Releases the subscription, its items and the benchmark session.
        /// </summary>
        [GlobalCleanup]
        public void Dispose()
        {
            m_lease?.Release();
            m_context.Dispose();
            m_subscription.Dispose();
            foreach (DataChangeMonitoredItem item in m_items)
            {
                item.Dispose();
            }
            m_factory.Dispose();
            m_fixture.TearDownSessions();
            GC.SuppressFinalize(this);
        }

        private readonly SubscriptionTests m_fixture = new();
        private readonly FakeTimeProvider m_clock = new();
        private Subscription m_subscription = null!;
        private DataChangeMonitoredItem[] m_items = null!;
        private OperationContext m_context = null!;
        private MonitoredItemQueueFactory m_factory = null!;
        private NotificationMessageLease? m_lease;
        private int m_sample;
    }
}
