// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.Subscriptions.Fakes;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Subscriptions
{
    /// <summary>
    /// Integration tests for V2 publish-dispatch pooled notification
    /// recycling. Validates that <see cref="IPooledEncodeable.Reuse"/>
    /// on a source-generated publish-payload type behaves correctly
    /// end-to-end: it resets fields, returns the instance to its
    /// activator's static pool, and a subsequent
    /// <c>CreateInstance()</c> hands the same recycled instance back
    /// with the sentinel cleared.
    /// </summary>
    [TestFixture]
    [Category("PooledNotificationDispatch")]
    [NonParallelizable]
    public sealed class PooledNotificationDispatchTests
    {
        [SetUp]
        public void SetUp()
        {
            m_completion = new FakeMessageAckQueue { PoolNotifications = true };
            m_telemetry = NUnitTelemetryContext.Create();
            m_mockServices = new Mock<ISubscriptionServiceSetClientMethods>();
            // Drain process-global pools so per-test instance identity
            // checks are stable. The pools are static on the closed
            // generic activator types, so prior tests in the run can
            // leave instances around; we evict everything we can see.
            DrainPool(DataChangeNotificationActivator.Instance);
            DrainPool(EventNotificationListActivator.Instance);
        }

        [Test]
        public void GeneratedMonitoredItemNotificationIsValueType()
        {
            // IsValueType="true" in the design: held inline by arrays and
            // queues, so there is nothing to pool.
            Assert.That(typeof(MonitoredItemNotification).IsValueType, Is.True);
            Assert.That(typeof(IPooledEncodeable).IsAssignableFrom(typeof(MonitoredItemNotification)), Is.False);
            Assert.That(MonitoredItemNotificationActivator.Instance.CreateInstance(),
                Is.EqualTo(default(MonitoredItemNotification)));
        }

        [Test]
        public void DoubleReuseOnGeneratedTypeIsIdempotent()
        {
            var rented = (DataChangeNotification)
                DataChangeNotificationActivator.Instance.CreateInstance();
            rented.Reuse();
            // Second Reuse must be a no-op: it must not re-add the
            // instance to the pool. We verify by renting twice — the
            // first rent gets the original; the second must be a
            // fresh new instance because the pool only ever held one
            // entry.
            rented.Reuse();
            var first = (DataChangeNotification)
                DataChangeNotificationActivator.Instance.CreateInstance();
            var second = (DataChangeNotification)
                DataChangeNotificationActivator.Instance.CreateInstance();
            Assert.That(first, Is.SameAs(rented));
            Assert.That(second, Is.Not.SameAs(rented));
        }

        [Test]
        public void ReuseOnDataChangeNotificationResetsMonitoredItemsAndPools()
        {
            var rented = (DataChangeNotification)
                DataChangeNotificationActivator.Instance.CreateInstance();
            rented.MonitoredItems = new MonitoredItemNotification[]
            {
                new() { ClientHandle = 1 },
                new() { ClientHandle = 2 }
            };
            Assert.That(rented.MonitoredItems.Count, Is.EqualTo(2));
            rented.Reuse();
            Assert.That(rented.MonitoredItems.Count, Is.Zero,
                "Reuse should drop the MonitoredItems backing reference");
            var reRented = (DataChangeNotification)
                DataChangeNotificationActivator.Instance.CreateInstance();
            Assert.That(reRented, Is.SameAs(rented));
        }

        [Test]
        public void GeneratedEventFieldListIsValueType()
        {
            // IsValueType="true" in the design: held inline by arrays and
            // queues, so there is nothing to pool.
            Assert.That(typeof(EventFieldList).IsValueType, Is.True);
            Assert.That(typeof(IPooledEncodeable).IsAssignableFrom(typeof(EventFieldList)), Is.False);
            var created = (EventFieldList)EventFieldListActivator.Instance.CreateInstance();
            Assert.That(created.ClientHandle, Is.Zero);
            Assert.That(created.EventFields.Count, Is.Zero);
        }

        [Test]
        public void ReuseOnEventNotificationListResetsAndPools()
        {
            var rented = (EventNotificationList)
                EventNotificationListActivator.Instance.CreateInstance();
            rented.Events = new EventFieldList[]
            {
                new() { ClientHandle = 5 }
            };
            Assert.That(rented.Events.Count, Is.EqualTo(1));
            rented.Reuse();
            Assert.That(rented.Events.Count, Is.Zero);
            var reRented = (EventNotificationList)
                EventNotificationListActivator.Instance.CreateInstance();
            Assert.That(reRented, Is.SameAs(rented));
        }

        [Test]
        public async Task DispatcherCallsReuseOnPayloadWhenPoolNotificationsEnabledAsync()
        {
            // Wire a TestMessageProcessor that mirrors the V2
            // Subscription dispatch contract: on data change, call
            // Reuse() on the pooled container (matching the production
            // code in Subscription.cs).
            DrainPool(DataChangeNotificationActivator.Instance);

            // Rent the container from its activator so we have a known
            // instance identity to assert pool re-entry against.
            var dataChange = (DataChangeNotification)
                DataChangeNotificationActivator.Instance.CreateInstance();
            dataChange.MonitoredItems = new[] { new MonitoredItemNotification { ClientHandle = 17 } };

            var stringTable = new List<string>();
            var availableSeq = new List<uint>();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 1
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 1,
                    NotificationData =
                    [
                        new ExtensionObject(dataChange)
                    ]
                }, availableSeq, stringTable).ConfigureAwait(false);

                await sut.DataChangeNotificationReceived
                    .WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }

            // After the dispatcher finally runs the reuse, the activator's
            // pool should contain the container, reset.
            var rentedContainer = (DataChangeNotification)
                DataChangeNotificationActivator.Instance.CreateInstance();
            Assert.That(rentedContainer, Is.SameAs(dataChange),
                "Pool should hand back the DataChangeNotification that was " +
                "reused after dispatch");
            Assert.That(rentedContainer.MonitoredItems.Count, Is.Zero,
                "Reused DataChangeNotification should have been reset");
        }

        [Test]
        public async Task RecycledMessageKeepsNoSessionStateAsync()
        {
            DrainPool(NotificationMessageActivator.Instance);
            var message = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
            message.SequenceNumber = 1;
            message.MoreNotifications = true;
            message.StringTable = ["one", "two"];
            message.NotificationData =
            [
                new ExtensionObject(new DataChangeNotification
                {
                    MonitoredItems = new[] { new MonitoredItemNotification { ClientHandle = 17 } }
                })
            ];

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 1
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(message, [], ["one", "two"]).ConfigureAwait(false);
                await sut.DataChangeNotificationReceived
                    .WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }

            var rented = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
            Assert.That(rented, Is.SameAs(message),
                "Pool should hand back the message that was recycled after dispatch");
            Assert.That(rented.MoreNotifications, Is.False);
            Assert.That(rented.StringTable.IsNull || rented.StringTable.Count == 0, Is.True);
            Assert.That(rented.NotificationData.Count, Is.Zero);
            Assert.That(new PublishResponse().NotificationMessage.MoreNotifications, Is.False);
        }

        [Test]
        public async Task DispatcherSkipsReuseWalkWhenPoolNotificationsDisabledAsync()
        {
            DrainPool(DataChangeNotificationActivator.Instance);
            m_completion.PoolNotifications = false;

            var dataChange = new DataChangeNotification
            {
                MonitoredItems = new[] { new MonitoredItemNotification { ClientHandle = 99 } }
            };

            var stringTable = new List<string>();
            var availableSeq = new List<uint>();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 1
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 1,
                    NotificationData =
                    [
                        new ExtensionObject(dataChange)
                    ]
                }, availableSeq, stringTable).ConfigureAwait(false);

                await sut.DataChangeNotificationReceived
                    .WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }

            // Pool is empty: nothing was returned because the dispatcher
            // skipped the reuse. CreateInstance allocates a fresh one.
            var fresh = (DataChangeNotification)
                DataChangeNotificationActivator.Instance.CreateInstance();
            Assert.That(fresh, Is.Not.SameAs(dataChange),
                "PoolNotifications=false must not return instances to pool");
            // The payload must NOT have been reset by the dispatcher.
            Assert.That(dataChange.MonitoredItems[0].ClientHandle, Is.EqualTo(99u),
                "PoolNotifications=false must leave the payload untouched");
        }

        /// <summary>
        /// Rent and discard up to <paramref name="limit"/> instances from
        /// the activator to drain its pool to empty (or near-empty) before
        /// a test runs. The static pools are process-global so prior
        /// tests in the same run can leave entries that confuse identity
        /// assertions.
        /// </summary>
        /// <typeparam name="T">The pooled encodeable element type.</typeparam>
        private static void DrainPool<T>(PooledEncodeableType<T> activator,
            int limit = 64)
            where T : class, IPooledEncodeable, new()
        {
            // CreateInstance always returns an instance; we can't tell
            // pool hit from miss from outside. Rent up to `limit` items;
            // dropped references will be collected eventually.
            for (int i = 0; i < limit; i++)
            {
                _ = activator.CreateInstance();
            }
        }

        private sealed class TestMessageProcessor : MessageProcessor
        {
            public TestMessageProcessor(ISubscriptionServiceSetClientMethods session,
                IMessageAckQueue completion, ITelemetryContext telemetry)
                : base(session, completion, telemetry)
            {
            }

            public AsyncManualResetEvent DataChangeNotificationReceived { get; } = new();
            public AsyncManualResetEvent EventNotificationReceived { get; } = new();
            public AsyncManualResetEvent KeepAliveNotificationReceived { get; } = new();
            public AsyncManualResetEvent StatusChangeNotificationReceived { get; } = new();

            protected override ValueTask OnDataChangeNotificationAsync(uint sequenceNumber,
                DateTime publishTime, DataChangeNotification notification,
                PublishState publishStateMask, IReadOnlyList<string> stringTable)
            {
                DataChangeNotificationReceived.Set();
                if (PoolNotifications)
                {
                    // Mirror the production reuse from Subscription.cs.
                    // Tested here in isolation so we don't drag in the
                    // full Subscription stack.
                    if (notification is IPooledEncodeable container)
                    {
                        container.Reuse();
                    }
                }
                return default;
            }

            protected override ValueTask OnEventDataNotificationAsync(uint sequenceNumber,
                DateTime publishTime, EventNotificationList notification,
                PublishState publishStateMask, IReadOnlyList<string> stringTable)
            {
                EventNotificationReceived.Set();
                return default;
            }

            protected override ValueTask OnKeepAliveNotificationAsync(uint sequenceNumber,
                DateTime publishTime, PublishState publishStateMask)
            {
                KeepAliveNotificationReceived.Set();
                return default;
            }

            protected override ValueTask OnStatusChangeNotificationAsync(uint sequenceNumber,
                DateTime publishTime, StatusChangeNotification notification,
                PublishState publishStateMask, IReadOnlyList<string> stringTable)
            {
                StatusChangeNotificationReceived.Set();
                return default;
            }
        }

        private FakeMessageAckQueue m_completion = null!;
        private ITelemetryContext m_telemetry = null!;
        private Mock<ISubscriptionServiceSetClientMethods> m_mockServices = null!;
    }
}
