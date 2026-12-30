// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

#pragma warning disable CA1861 // literal arrays in assertions are clearer than shared fields

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Monitored Item Service Set test cases.
    /// </summary>
    public partial class CoreServicesComplianceTests
    {
        private static string UniqueMessage(string prefix)
        {
            return prefix + "-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        }

        private async Task WriteIntsAsync(ComplianceSession session, NodeId nodeId, IEnumerable<int> values, int pauseMs = 0)
        {
            foreach (int value in values)
            {
                StatusCode status = await session.WriteValueAsync(nodeId, new DataValue(new Variant(value)))
                    .ConfigureAwait(false);
                Assert.That(status, Is.EqualTo(StatusCodes.Good));
                if (pauseMs > 0)
                {
                    await ComplianceExtensions.DelayAsync(pauseMs).ConfigureAwait(false);
                }
            }
        }

        private static int[] IntValues(IEnumerable<MonitoredItemNotification> items)
        {
            return items.Select(i => i.Value.WrappedValue.TryGetValue(out int v) ? v : int.MinValue).ToArray();
        }

        /// <summary>
        /// Wait for the initial value of every item so that later writes are counted alone.
        /// </summary>
        private static Task<PublishResult> DrainInitialAsync(ComplianceSession session, int itemCount)
        {
            return session.PublishUntilAsync(r => r.DataChanges.Count >= itemCount);
        }

        /// <summary>
        /// A monitored item on a structure Value delivers the structure in the encoding of the
        /// message, whatever data encoding is requested (OPC 10000-4 §7.28, 1.05.07: the Server
        /// shall ignore the parameter). An event item with a data encoding is created too.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Alternate Encoding | 001")]
        [Property("Compliance", "Monitor Complex Value | 001")]
        public async Task MonitorStructureIgnoresTheDataEncodingAsync()
        {
            MonitoredItemCreateRequest eventItem = EventItem(4, EventFilterFor("unused"));
            ReadValueId notifier = eventItem.ItemToMonitor;
            notifier.DataEncoding = new QualifiedName("Modbus");
            eventItem.ItemToMonitor = notifier;

            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId,
                ValueItem(EuRange, 1, dataEncoding: new QualifiedName(BrowseNames.DefaultBinary)),
                ValueItem(EuRange, 2, dataEncoding: new QualifiedName(BrowseNames.DefaultXml)),
                ValueItem(EuRange, 3, dataEncoding: new QualifiedName("Modbus")),
                eventItem).ConfigureAwait(false);
            Assert.That(created.Results.ToArray()!.Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));

            PublishResult result = await DrainInitialAsync(m_session, 3).ConfigureAwait(false);
            foreach (uint handle in new uint[] { 1, 2, 3 })
            {
                MonitoredItemNotification item = result.ForHandle(handle).First();
                Assert.That(item.Value.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(item.Value.WrappedValue.TryGetValue(out ExtensionObject extension), Is.True);
                Assert.That(extension.TryGetAsXml(out _), Is.False);
                Assert.That(extension.TryGetValue(out Range? _, m_server.MessageContext), Is.True);
            }
        }

        /// <summary>
        /// A monitored item on a structure that contains a structure (ServerStatus with its
        /// BuildInfo) delivers the nested structure.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Complex Value | 002")]
        public async Task MonitorNestedStructureAsync()
        {
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session
                .CreateItemsAsync(subscriptionId, ValueItem(VariableIds.Server_ServerStatus, 1, samplingInterval: 100))
                .ConfigureAwait(false);
            Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            PublishResult result = await m_session.PublishUntilAsync(r => r.ForHandle(1).Count() >= 2)
                .ConfigureAwait(false);
            MonitoredItemNotification item = result.ForHandle(1).First();
            Assert.That(item.Value.WrappedValue.TryGetValue(out ExtensionObject extension), Is.True);
            Assert.That(extension.TryGetValue(out ServerStatusDataType? status, m_server.MessageContext), Is.True);
            Assert.That(status!.BuildInfo, Is.Not.Null);
            Assert.That(status.BuildInfo.ProductUri, Is.Not.Empty);
        }

        /// <summary>
        /// A Reporting and a Sampling item are created and deleted.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Basic | 008")]
        [Property("Compliance", "Monitor Basic | 013")]
        public async Task CreateAndDeleteReportingAndSamplingItemsAsync(
            [Values(MonitoringMode.Reporting, MonitoringMode.Sampling)] MonitoringMode mode)
        {
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session
                .CreateItemsAsync(subscriptionId, ValueItem(N("Scalar_Static_Int32"), 1, mode: mode))
                .ConfigureAwait(false);
            Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            DeleteMonitoredItemsResponse deleted = await m_session
                .DeleteItemsAsync(subscriptionId, created.Results[0].MonitoredItemId).ConfigureAwait(false);
            Assert.That(deleted.Results[0], Is.EqualTo(StatusCodes.Good));
            DeleteMonitoredItemsResponse again = await m_session
                .DeleteItemsAsync(subscriptionId, created.Results[0].MonitoredItemId).ConfigureAwait(false);
            Assert.That(again.Results[0], Is.EqualTo(StatusCodes.BadMonitoredItemIdInvalid));
        }

        /// <summary>
        /// Events of the Server object reach a Reporting item, not a Sampling or Disabled item,
        /// stop after SetMonitoringMode Disabled and after the item is deleted.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Basic | 029")]
        [Property("Compliance", "Monitor Basic | 030")]
        [Property("Compliance", "Monitor Basic | 031")]
        [Property("Compliance", "Monitor Basic | 032")]
        [Property("Compliance", "Monitor Basic | 033")]
        [Property("Compliance", "Subscription Basic | 064")]
        [Property("Compliance", "Subscription Basic | 065")]
        [Property("Compliance", "Monitor Complex Event Filter | 001")]
        public async Task ServerEventsFollowTheMonitoringModeAsync()
        {
            string message = UniqueMessage("ModeEvents");
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId,
                EventItem(1, EventFilterFor(message), mode: MonitoringMode.Reporting),
                EventItem(2, EventFilterFor(message), mode: MonitoringMode.Sampling),
                EventItem(3, EventFilterFor(message), mode: MonitoringMode.Disabled)).ConfigureAwait(false);
            Assert.That(created.Results.ToArray()!.Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));

            RaiseSystemEvent(message);
            PublishResult first = await m_session.PublishUntilAsync(r => r.EventsForHandle(1).Any()).ConfigureAwait(false);
            Assert.That(first.EventsForHandle(1).Count(), Is.EqualTo(1), "029 Reporting");
            Assert.That(first.EventsForHandle(2), Is.Empty, "030 Sampling");
            Assert.That(first.EventsForHandle(3), Is.Empty, "031 Disabled");

            // 032: disable the reporting item.
            SetMonitoringModeResponse disabled = await m_session
                .SetMonitoringModeAsync(subscriptionId, MonitoringMode.Disabled, created.Results[0].MonitoredItemId)
                .ConfigureAwait(false);
            Assert.That(disabled.Results[0], Is.EqualTo(StatusCodes.Good));
            RaiseSystemEvent(message);
            PublishResult second = await m_session.PublishUntilAsync(r => r.KeepAlives >= 1, 3000).ConfigureAwait(false);
            Assert.That(second.Events, Is.Empty, "032");

            // 033: re-enable then delete it.
            await m_session.SetMonitoringModeAsync(subscriptionId, MonitoringMode.Reporting, created.Results[0].MonitoredItemId)
                .ConfigureAwait(false);
            await m_session.DeleteItemsAsync(subscriptionId, created.Results[0].MonitoredItemId).ConfigureAwait(false);
            RaiseSystemEvent(message);
            PublishResult third = await m_session.PublishUntilAsync(r => r.KeepAlives >= 1, 3000).ConfigureAwait(false);
            Assert.That(third.Events, Is.Empty, "033");
        }

        /// <summary>
        /// An event item without a filter is refused or gets the default fields; an item with an
        /// OfType filter receives only events of that type, one for BaseEventType receives all.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Complex Event Filter | 002")]
        [Property("Compliance", "Monitor Complex Event Filter | 003")]
        [Property("Compliance", "Monitor Complex Event Filter | 004")]
        public async Task EventItemsWithAndWithoutTypeFiltersAsync()
        {
            string message = UniqueMessage("TypeFilter");
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId,
                EventItem(1, null),
                EventItem(2, EventFilterFor(message, ObjectTypeIds.AuditEventType)),
                EventItem(3, EventFilterFor(message, ObjectTypeIds.BaseEventType))).ConfigureAwait(false);
            Assert.That(created.Results[0].StatusCode, Is.AnyOf(StatusCodes.Good, StatusCodes.BadMonitoredItemFilterInvalid));
            Assert.That(created.Results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(created.Results[2].StatusCode, Is.EqualTo(StatusCodes.Good));

            RaiseSystemEvent(message);
            PublishResult result = await m_session.PublishUntilAsync(r => r.EventsForHandle(3).Any()).ConfigureAwait(false);
            Assert.That(result.EventsForHandle(2), Is.Empty, "003 TypeOf another type");
            Assert.That(result.EventsForHandle(3).Count(), Is.EqualTo(1), "004 TypeOf BaseEventType");
        }

        /// <summary>
        /// A slow sampling interval on the server clock is honored even with a fast
        /// publishing interval.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Basic | 035")]
        public async Task SlowSamplingOfTheServerClockAsync()
        {
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 100).ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId, ValueItem(VariableIds.Server_ServerStatus_CurrentTime, 1, samplingInterval: 2000))
                .ConfigureAwait(false);
            Assert.That(created.Results[0].RevisedSamplingInterval, Is.EqualTo(2000));
            PublishResult result = await m_session.PublishUntilAsync(_ => false, 4500).ConfigureAwait(false);
            int count = result.ForHandle(1).Count();
            Assert.That(count, Is.InRange(2, 4), "about one value every 2 s");
        }

        /// <summary>
        /// An IndexRange outside the bounds of a ByteString or String array yields
        /// BadIndexRangeNoData in the notification.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Basic | Err-014a")]
        [Property("Compliance", "Monitor Basic | Err-014b")]
        [Property("Compliance", "Subscription Basic | Err-030")]
        public async Task IndexRangeOutsideTheArrayAsync()
        {
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId,
                ValueItem(N("Scalar_Static_Arrays_ByteString"), 1, indexRange: "1000:1001"),
                ValueItem(N("Scalar_Static_Arrays_String"), 2, indexRange: "1000:1001")).ConfigureAwait(false);
            var createdHandles = new List<uint>();
            for (int ii = 0; ii < 2; ii++)
            {
                StatusCode status = created.Results[ii].StatusCode;
                if (status == StatusCodes.Good)
                {
                    createdHandles.Add((uint)ii + 1);
                    continue;
                }
                Assert.That(status, Is.EqualTo(StatusCodes.BadIndexRangeNoData));
            }

            // a rejected item has no notifications; only the created ones are drained and checked.
            PublishResult result = await DrainInitialAsync(m_session, createdHandles.Count).ConfigureAwait(false);
            foreach (uint handle in createdHandles)
            {
                MonitoredItemNotification item = result.ForHandle(handle).First();
                Assert.That(item.Value.StatusCode, Is.EqualTo(StatusCodes.BadIndexRangeNoData));
            }
        }

        /// <summary>
        /// A monitored item whose node is deleted is still deleted with Good, and the node then
        /// reads as BadNodeIdUnknown.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Basic | Err-036")]
        public async Task DeleteItemOfADeletedNodeAsync()
        {
            ComplianceSession admin = await OpenAsync("DeletedNodeItem", UserToken(AdminUser, AdminPassword))
                .ConfigureAwait(false);
            try
            {
                NodeId nodeId = await AddFolderAsync(admin, N("CTT"), "DeletedNodeItem").ConfigureAwait(false);
                uint subscriptionId = await admin.CreateSubscriptionAsync().ConfigureAwait(false);
                CreateMonitoredItemsResponse created = await admin.CreateItemsAsync(
                    subscriptionId, ValueItem(nodeId, 1, attributeId: Attributes.DisplayName)).ConfigureAwait(false);
                Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                await DeleteNodeAsync(admin, nodeId).ConfigureAwait(false);

                DeleteMonitoredItemsResponse deleted = await admin
                    .DeleteItemsAsync(subscriptionId, created.Results[0].MonitoredItemId).ConfigureAwait(false);
                Assert.That(deleted.Results[0], Is.EqualTo(StatusCodes.Good));
                DataValue read = await admin.ReadValueAsync(nodeId, Attributes.DisplayName).ConfigureAwait(false);
                Assert.That(read.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            }
            finally
            {
                await admin.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Value change cases: a Disabled item reports nothing, valid and invalid NodeIds in one
        /// call get their own results, a non-Value attribute of an Object reports once, sampling
        /// interval 0 is revised to the fastest rate, matrices are monitored, and the initial
        /// values are Good.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Value Change | 002")]
        [Property("Compliance", "Monitor Value Change | 021")]
        [Property("Compliance", "Monitor Value Change | 037")]
        [Property("Compliance", "Monitor Value Change | 039")]
        [Property("Compliance", "Monitor Value Change | 041")]
        [Property("Compliance", "Monitor Value Change | 046")]
        public async Task ValueChangeCasesAsync()
        {
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 5000, maxKeepAliveCount: 3)
                .ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId,
                ValueItem(N("Scalar_Static_Int32"), 1, mode: MonitoringMode.Disabled),
                ValueItem(N("Scalar_Static_Double"), 2),
                ValueItem(N("DoesNotExist_Item"), 3),
                ValueItem(ObjectIds.Server, 4, attributeId: Attributes.BrowseName),
                ValueItem(N("Scalar_Static_Arrays2D_Int32"), 5),
                ValueItem(N("Scalar_Static_Int16"), 6, samplingInterval: 0)).ConfigureAwait(false);
            Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(created.Results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(created.Results[2].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown), "021");
            Assert.That(created.Results[3].StatusCode, Is.EqualTo(StatusCodes.Good), "037");
            Assert.That(created.Results[4].StatusCode, Is.EqualTo(StatusCodes.Good), "041");
            Assert.That(created.Results[5].StatusCode, Is.EqualTo(StatusCodes.Good), "039");
            Assert.That(created.Results[5].RevisedSamplingInterval, Is.GreaterThanOrEqualTo(0).And.LessThan(5000), "039");

            PublishResult result = await m_session.PublishUntilAsync(
                r => r.ForHandle(2).Any() && r.ForHandle(4).Any() && r.ForHandle(5).Any() && r.ForHandle(6).Any())
                .ConfigureAwait(false);
            Assert.That(result.ForHandle(1), Is.Empty, "002");
            Assert.That(result.ForHandle(4).Count(), Is.EqualTo(1), "037");
            Assert.That(result.ForHandle(4).First().Value.WrappedValue.TryGetValue(out QualifiedName name), Is.True);
            Assert.That(name.Name, Is.EqualTo(BrowseNames.Server));
            MonitoredItemNotification matrix = result.ForHandle(5).First();
            Assert.That(matrix.Value.WrappedValue.TypeInfo.ValueRank, Is.EqualTo(ValueRanks.TwoDimensions), "041");
            foreach (MonitoredItemNotification item in result.DataChanges.Select(d => d.Item))
            {
                Assert.That(item.Value.StatusCode, Is.EqualTo(StatusCodes.Good), "046");
            }
        }

        /// <summary>
        /// An IndexRange on a scalar Variable of each type is rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Value Change | Err-002")]
        public async Task IndexRangeOnScalarsAsync()
        {
            string[] types =
            [
                "Boolean", "Byte", "SByte", "DateTime", "Decimal", "Double", "Float", "Guid", "Int16", "UInt16",
                "Int32", "UInt32", "Int64", "UInt64", "XmlElement"
            ];
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            MonitoredItemCreateRequest[] items = types
                .Select((t, ii) => ValueItem(N("Scalar_Static_" + t), (uint)ii + 1, indexRange: "1"))
                .ToArray();
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(subscriptionId, items)
                .ConfigureAwait(false);
            var goodHandles = new List<uint>();
            for (int ii = 0; ii < types.Length; ii++)
            {
                StatusCode status = created.Results[ii].StatusCode;
                if (status == StatusCodes.Good)
                {
                    goodHandles.Add((uint)ii + 1);
                    continue;
                }
                Assert.That(status, Is.AnyOf(StatusCodes.BadIndexRangeInvalid, StatusCodes.BadIndexRangeNoData), types[ii]);
            }
            if (goodHandles.Count > 0)
            {
                PublishResult result = await DrainInitialAsync(m_session, goodHandles.Count).ConfigureAwait(false);
                foreach (uint handle in goodHandles)
                {
                    Assert.That(result.ForHandle(handle).First().Value.StatusCode,
                        Is.AnyOf(StatusCodes.BadIndexRangeNoData, StatusCodes.BadIndexRangeInvalid), types[handle - 1]);
                }
            }
        }

        /// <summary>
        /// A queue size of MaxUInt32 is revised to a queue the server supports, at least the size
        /// of the conformance unit; a Sampling item reports nothing.
        /// </summary>
        [TestCase(1u)]
        [TestCase(2u)]
        [TestCase(5u)]
        [TestCase(10u)]
        [Property("Compliance", "Monitor QueueSize_1 | 001")]
        [Property("Compliance", "Monitor MinQueueSize_02 | 001")]
        [Property("Compliance", "Monitor MinQueueSize_05 | 001")]
        [Property("Compliance", "Monitor MinQueueSize_10 | 001")]
        public async Task MaxQueueSizeIsRevisedAsync(uint minimum)
        {
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId,
                ValueItem(N("Scalar_Static_Int32"), 1, queueSize: uint.MaxValue, mode: MonitoringMode.Sampling))
                .ConfigureAwait(false);
            Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(created.Results[0].RevisedQueueSize, Is.GreaterThanOrEqualTo(minimum));
            Assert.That(created.Results[0].RevisedQueueSize, Is.LessThan(uint.MaxValue));
            PublishResult result = await m_session.PublishUntilAsync(r => r.KeepAlives >= 1, 3000).ConfigureAwait(false);
            Assert.That(result.ForHandle(1), Is.Empty);
        }

        /// <summary>
        /// More writes than the queue holds: with DiscardOldest the newest values are kept,
        /// without it the oldest values and the newest one.
        /// </summary>
        [TestCase(1u, true)]
        [TestCase(1u, false)]
        [TestCase(2u, true)]
        [TestCase(2u, false)]
        [TestCase(5u, true)]
        [TestCase(5u, false)]
        [TestCase(10u, true)]
        [TestCase(10u, false)]
        [Property("Compliance", "Monitor QueueSize_1 | 002")]
        [Property("Compliance", "Monitor QueueSize_1 | 003")]
        [Property("Compliance", "Monitor MinQueueSize_02 | 003")]
        [Property("Compliance", "Monitor MinQueueSize_02 | 004")]
        [Property("Compliance", "Monitor MinQueueSize_05 | 003")]
        [Property("Compliance", "Monitor MinQueueSize_05 | 004")]
        [Property("Compliance", "Monitor MinQueueSize_10 | 002")]
        [Property("Compliance", "Monitor MinQueueSize_10 | 003")]
        public async Task QueueOverflowFollowsDiscardOldestAsync(uint queueSize, bool discardOldest)
        {
            NodeId nodeId = N("Scalar_Static_Int32");
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 1000).ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId, ValueItem(nodeId, 1, queueSize: queueSize, discardOldest: discardOldest))
                .ConfigureAwait(false);
            Assert.That(created.Results[0].RevisedQueueSize, Is.EqualTo(queueSize));
            await DrainInitialAsync(m_session, 1).ConfigureAwait(false);

            int count = (int)queueSize + 3;
            int[] written = Enumerable.Range(1000, count).ToArray();
            await WriteIntsAsync(m_session, nodeId, written).ConfigureAwait(false);
            PublishResult result = await m_session.PublishUntilAsync(r => r.ForHandle(1).Any()).ConfigureAwait(false);
            int[] received = IntValues(result.ForHandle(1));

            int[] expected = discardOldest
                ? written.Skip(count - (int)queueSize).ToArray()
                : written.Take((int)queueSize - 1).Append(written[count - 1]).ToArray();
            Assert.That(received, Is.EqualTo(expected));
            if (queueSize > 1)
            {
                MonitoredItemNotification marked = discardOldest
                    ? result.ForHandle(1).First()
                    : result.ForHandle(1).Last();
                Assert.That(marked.Value.StatusCode.Overflow, Is.True, "Overflow bit");
            }
        }

        /// <summary>
        /// A queue of two with a slow subscription: a value, a keep-alive, a value.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor MinQueueSize_02 | 002")]
        public async Task QueueOfTwoWithKeepAlivesAsync()
        {
            NodeId nodeId = N("Scalar_Static_Int32");
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 1000, maxKeepAliveCount: 5)
                .ConfigureAwait(false);
            await m_session.CreateItemsAsync(subscriptionId, ValueItem(nodeId, 1, queueSize: 2)).ConfigureAwait(false);
            await DrainInitialAsync(m_session, 1).ConfigureAwait(false);

            await WriteIntsAsync(m_session, nodeId, [11]).ConfigureAwait(false);
            PublishResult first = await m_session.PublishUntilAsync(r => r.ForHandle(1).Any()).ConfigureAwait(false);
            Assert.That(IntValues(first.ForHandle(1)), Is.EqualTo(new[] { 11 }));
            PublishResponse keepAlive = await m_session.PublishAsync().ConfigureAwait(false);
            Assert.That(keepAlive.NotificationMessage.NotificationData.Count, Is.Zero);
            await WriteIntsAsync(m_session, nodeId, [12]).ConfigureAwait(false);
            PublishResult second = await m_session.PublishUntilAsync(r => r.ForHandle(1).Any()).ConfigureAwait(false);
            Assert.That(IntValues(second.ForHandle(1)), Is.EqualTo(new[] { 12 }));
        }

        /// <summary>
        /// Values queued before an item is disabled are discarded; re-enabling reports the
        /// current value.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor MinQueueSize_02 | 005")]
        public async Task DisablingAnItemDiscardsItsQueueAsync()
        {
            NodeId nodeId = N("Scalar_Static_Int32");
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 500).ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session
                .CreateItemsAsync(subscriptionId, ValueItem(nodeId, 1, queueSize: 2)).ConfigureAwait(false);
            uint itemId = created.Results[0].MonitoredItemId;
            await DrainInitialAsync(m_session, 1).ConfigureAwait(false);

            await WriteIntsAsync(m_session, nodeId, [21, 22]).ConfigureAwait(false);
            PublishResult first = await m_session.PublishUntilAsync(r => r.ForHandle(1).Count() >= 2).ConfigureAwait(false);
            Assert.That(IntValues(first.ForHandle(1)), Is.EqualTo(new[] { 21, 22 }));

            await WriteIntsAsync(m_session, nodeId, [23, 24]).ConfigureAwait(false);
            await m_session.SetMonitoringModeAsync(subscriptionId, MonitoringMode.Disabled, itemId).ConfigureAwait(false);
            PublishResult disabled = await m_session.PublishUntilAsync(r => r.KeepAlives >= 1, 3000).ConfigureAwait(false);
            Assert.That(disabled.ForHandle(1), Is.Empty);

            await m_session.SetMonitoringModeAsync(subscriptionId, MonitoringMode.Reporting, itemId).ConfigureAwait(false);
            PublishResult enabled = await m_session.PublishUntilAsync(r => r.ForHandle(1).Any()).ConfigureAwait(false);
            Assert.That(IntValues(enabled.ForHandle(1)), Is.EqualTo(new[] { 24 }));
        }

        /// <summary>
        /// ModifyMonitoredItems changes the ClientHandle of an item and the queue sizes of the
        /// others; a queue size of 0 is revised to 1.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor MinQueueSize_02 | 006")]
        [Property("Compliance", "Monitor MinQueueSize_02 | 007")]
        [Property("Compliance", "Monitor MinQueueSize_02 | 010")]
        public async Task ModifyClientHandleAndQueueSizesAsync()
        {
            string[] names = ["Int16", "Int32", "UInt16", "UInt32", "Int64"];
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId,
                names.Select((n, ii) => ValueItem(N("Scalar_Static_" + n), (uint)ii + 1)).ToArray()).ConfigureAwait(false);
            await DrainInitialAsync(m_session, names.Length).ConfigureAwait(false);

            MonitoredItemModifyRequest[] modify = created.Results.ToArray()!
                .Select((r, ii) => new MonitoredItemModifyRequest
                {
                    MonitoredItemId = r.MonitoredItemId,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = ii == 0 ? 100u : (uint)ii + 1,
                        SamplingInterval = 0,
                        QueueSize = ii < names.Length / 2 ? 0u : 2u,
                        DiscardOldest = true
                    }
                })
                .ToArray();
            ModifyMonitoredItemsResponse modified = await m_session.ModifyItemsAsync(subscriptionId, modify)
                .ConfigureAwait(false);
            for (int ii = 0; ii < names.Length; ii++)
            {
                Assert.That(modified.Results[ii].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(modified.Results[ii].RevisedQueueSize, Is.EqualTo(ii < names.Length / 2 ? 1u : 2u), names[ii]);
            }

            NodeId first = N("Scalar_Static_Int16");
            await m_session.WriteValueAsync(first, new DataValue(new Variant((short)77))).ConfigureAwait(false);
            PublishResult result = await m_session.PublishUntilAsync(r => r.ForHandle(100).Any()).ConfigureAwait(false);
            Assert.That(result.ForHandle(100), Is.Not.Empty);
            Assert.That(result.ForHandle(1), Is.Empty);
        }

        /// <summary>
        /// Many items are modified at once: sampling 5000/500 ms alternating, queue size growing
        /// by 2 from 0, DiscardOldest true for the first half; the second half is disabled.
        /// </summary>
        [TestCase(5)]
        [TestCase(10)]
        [TestCase(100)]
        [TestCase(500)]
        [TestCase(5000)]
        [Property("Compliance", "Monitor MinQueueSize_02 | 008")]
        [Property("Compliance", "Monitor Items 10 | 003")]
        [Property("Compliance", "Monitor Items 10 | 004")]
        [Property("Compliance", "Monitor Items 100 | 003")]
        [Property("Compliance", "Monitor Items 500 | 003")]
        [Property("Compliance", "Monitor Items 5000 | 003")]
        public async Task ModifyManyItemsAsync(int count)
        {
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 1000).ConfigureAwait(false);
            uint[] ids = await CreateManyAsync(m_session, subscriptionId, count).ConfigureAwait(false);
            int perCall = await MaxPerCallAsync().ConfigureAwait(false);

            for (int offset = 0; offset < count; offset += perCall)
            {
                MonitoredItemModifyRequest[] modify = Enumerable.Range(offset, Math.Min(perCall, count - offset))
                    .Select(ii => new MonitoredItemModifyRequest
                    {
                        MonitoredItemId = ids[ii],
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = (uint)ii + 1,
                            SamplingInterval = ii % 2 == 0 ? 5000 : 500,
                            QueueSize = (uint)(2 * ii),
                            DiscardOldest = ii < count / 2
                        }
                    })
                    .ToArray();
                ModifyMonitoredItemsResponse modified = await m_session.ModifyItemsAsync(subscriptionId, modify)
                    .ConfigureAwait(false);
                for (int jj = 0; jj < modify.Length; jj++)
                {
                    int ii = offset + jj;
                    Assert.That(modified.Results[jj].StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(modified.Results[jj].RevisedSamplingInterval, Is.EqualTo(ii % 2 == 0 ? 5000 : 500));
                    Assert.That(modified.Results[jj].RevisedQueueSize, Is.GreaterThanOrEqualTo(Math.Max(1u, Math.Min(2u * (uint)ii, 2u))));
                }
            }

            for (int offset = count / 2; offset < count; offset += perCall)
            {
                uint[] disable = ids.Skip(offset).Take(Math.Min(perCall, count - offset)).ToArray();
                SetMonitoringModeResponse mode = await m_session
                    .SetMonitoringModeAsync(subscriptionId, MonitoringMode.Disabled, disable).ConfigureAwait(false);
                Assert.That(mode.Results.ToArray(), Is.All.EqualTo(StatusCodes.Good));
            }
            await m_session.DeleteSubscriptionsAsync(subscriptionId).ConfigureAwait(false);
        }

        private async Task<int> MaxPerCallAsync()
        {
            DataValue limit = await m_session
                .ReadValueAsync(VariableIds.Server_ServerCapabilities_OperationLimits_MaxMonitoredItemsPerCall)
                .ConfigureAwait(false);
            return limit.WrappedValue.TryGetValue(out uint max) && max > 0 ? (int)max : 1000;
        }

        private static readonly string[] s_scalarTypes =
        [
            "Boolean", "Byte", "SByte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64", "Float",
            "Double", "String", "DateTime", "Guid", "ByteString"
        ];

        /// <summary>
        /// Create <paramref name="count"/> Value items with default parameters, in calls of
        /// MaxMonitoredItemsPerCall, over the scalar static Variables of every type.
        /// </summary>
        private async Task<uint[]> CreateManyAsync(
            ComplianceSession session,
            uint subscriptionId,
            int count,
            uint firstHandle = 1)
        {
            int perCall = await MaxPerCallAsync().ConfigureAwait(false);
            var ids = new List<uint>();
            for (int offset = 0; offset < count; offset += perCall)
            {
                MonitoredItemCreateRequest[] items = Enumerable.Range(offset, Math.Min(perCall, count - offset))
                    .Select(ii => ValueItem(
                        N("Scalar_Static_" + s_scalarTypes[ii % s_scalarTypes.Length]),
                        firstHandle + (uint)ii,
                        samplingInterval: -1))
                    .ToArray();
                CreateMonitoredItemsResponse created = await session.CreateItemsAsync(subscriptionId, items)
                    .ConfigureAwait(false);
                Assert.That(created.Results.ToArray()!.Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                ids.AddRange(created.Results.ToArray()!.Select(r => r.MonitoredItemId));
            }
            return ids.ToArray();
        }

        /// <summary>
        /// The monitored item capacity of a conformance unit: one subscription with N items
        /// delivers N initial values; three subscriptions at 100, 1000 and 5000 ms with N items
        /// each deliver theirs.
        /// </summary>
        [TestCase(10)]
        [TestCase(100)]
        [TestCase(500)]
        [TestCase(5000)]
        [Property("Compliance", "Monitor Items 10 | 001")]
        [Property("Compliance", "Monitor Items 10 | 002")]
        [Property("Compliance", "Monitor Items 100 | 001")]
        [Property("Compliance", "Monitor Items 100 | 002")]
        [Property("Compliance", "Monitor Items 500 | 001")]
        [Property("Compliance", "Monitor Items 500 | 002")]
        [Property("Compliance", "Monitor Items 5000 | 001")]
        [Property("Compliance", "Monitor Items 5000 | 002")]
        public async Task MonitoredItemCapacityAsync(int count)
        {
            var subscriptions = new List<uint>();
            foreach (double interval in new[] { 100.0, 1000.0, 5000.0 })
            {
                uint subscriptionId = await m_session
                    .CreateSubscriptionAsync(publishingInterval: interval, maxKeepAliveCount: 3)
                    .ConfigureAwait(false);
                subscriptions.Add(subscriptionId);
                await CreateManyAsync(m_session, subscriptionId, count, (uint)(subscriptions.Count * 100000))
                    .ConfigureAwait(false);
            }

            PublishResult result = await m_session
                .PublishUntilAsync(r => r.DataChanges.Count >= 3 * count, 60000).ConfigureAwait(false);
            foreach (uint subscriptionId in subscriptions)
            {
                int perSubscription = result.DataChanges
                    .Where(d => d.SubscriptionId == subscriptionId)
                    .Select(d => d.Item.ClientHandle)
                    .Distinct()
                    .Count();
                Assert.That(perSubscription, Is.EqualTo(count), subscriptionId.ToString(CultureInfo.InvariantCulture));
            }
            await m_session.DeleteSubscriptionsAsync(subscriptions.ToArray()).ConfigureAwait(false);
        }

        /// <summary>
        /// Items for Server object events and scalar Variables in the same subscription.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Items 10 | 005")]
        [Property("Compliance", "Monitor Items 10 | 006")]
        [Property("Compliance", "Monitor Items 10 | 007")]
        public async Task EventAndDataItemsTogetherAsync([Values(1, 3)] int eventItems)
        {
            string message = UniqueMessage("MixedItems");
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            var items = new List<MonitoredItemCreateRequest>();
            for (int ii = 0; ii < eventItems; ii++)
            {
                items.Add(EventItem(1000 + (uint)ii, EventFilterFor(message)));
            }
            for (int ii = 0; ii < 10 - eventItems; ii++)
            {
                items.Add(ValueItem(N("Scalar_Static_" + s_scalarTypes[ii]), (uint)ii + 1));
            }
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(subscriptionId, items.ToArray())
                .ConfigureAwait(false);
            Assert.That(created.Results.ToArray()!.Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));

            RaiseSystemEvent(message);
            PublishResult result = await m_session
                .PublishUntilAsync(r => r.Events.Count >= eventItems && r.DataChanges.Count >= 10 - eventItems)
                .ConfigureAwait(false);
            Assert.That(result.Events.Select(e => e.Event.ClientHandle).Distinct().Count(), Is.EqualTo(eventItems));
            Assert.That(result.DataChanges.Select(d => d.Item.ClientHandle).Distinct().Count(), Is.EqualTo(10 - eventItems));
        }

        /// <summary>
        /// More items than MaxMonitoredItemsPerCall in one CreateMonitoredItems call are rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Items 2 | Err-001")]
        [Property("Compliance", "Monitor Items 10 | Err-001")]
        [Property("Compliance", "Monitor Items 100 | Err-001")]
        [Property("Compliance", "Monitor Items 500 | Err-001")]
        [Property("Compliance", "Monitor Items 5000 | Err-001")]
        public async Task TooManyItemsInOneCallAreRejectedAsync()
        {
            int max = await MaxPerCallAsync().ConfigureAwait(false);
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            MonitoredItemCreateRequest[] items = Enumerable.Range(0, max + 1)
                .Select(ii => ValueItem(N("Scalar_Static_Int32"), (uint)ii + 1))
                .ToArray();
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_session.CreateItemsAsync(subscriptionId, items).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
        }

        /// <summary>
        /// MaxNotificationsPerPublish limits each Publish; the remaining notifications follow in
        /// the next ones.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor MinQueueSize_02 | 009")]
        [Property("Compliance", "Monitor MinQueueSize_05 | 005")]
        [Property("Compliance", "Monitor QueueSize_1 | 005")]
        public async Task MaxNotificationsPerPublishSplitsTheQueuesAsync()
        {
            string[] names = ["Int16", "Int32", "UInt16", "UInt32", "Int64"];
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 500).ConfigureAwait(false);
            await m_session.CreateItemsAsync(
                subscriptionId,
                names.Select((n, ii) => ValueItem(N("Scalar_Static_" + n), (uint)ii + 1, queueSize: 2, discardOldest: false))
                    .ToArray()).ConfigureAwait(false);
            await DrainInitialAsync(m_session, names.Length).ConfigureAwait(false);

            ModifySubscriptionResponse modified = await m_session
                .ModifySubscriptionAsync(subscriptionId, publishingInterval: 500, maxNotificationsPerPublish: 3)
                .ConfigureAwait(false);
            Assert.That(modified.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));

            for (int round = 0; round < 3; round++)
            {
                for (int ii = 0; ii < names.Length; ii++)
                {
                    NodeId nodeId = N("Scalar_Static_" + names[ii]);
                    DataValue current = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
                    Variant next = names[ii] switch
                    {
                        "Int16" => new Variant((short)(round + 1)),
                        "Int32" => new Variant(round + 1),
                        "UInt16" => new Variant((ushort)(round + 1)),
                        "UInt32" => new Variant((uint)(round + 1)),
                        _ => new Variant((long)(round + 1))
                    };
                    Assert.That(current.StatusCode, Is.EqualTo(StatusCodes.Good));
                    await m_session.WriteValueAsync(nodeId, new DataValue(next)).ConfigureAwait(false);
                }
            }

            // 5 items x queue 2 = 10 notifications, at most 3 per Publish.
            var counts = new List<int>();
            PublishResult result = await m_session.PublishUntilAsync(r =>
            {
                counts.Add(r.Responses[r.Responses.Count - 1].NotificationMessage.NotificationData.Count == 0
                    ? 0
                    : r.Responses[r.Responses.Count - 1].NotificationMessage.NotificationData.ToArray()!
                        .Sum(d => d.TryGetValue(out DataChangeNotification? dc) ? dc!.MonitoredItems.Count : 0));
                return r.DataChanges.Count >= 10;
            }).ConfigureAwait(false);
            Assert.That(result.DataChanges, Has.Count.EqualTo(10));
            Assert.That(counts.Max(), Is.LessThanOrEqualTo(3));
        }

        /// <summary>
        /// Queue sizes are changed after values were queued: a grown queue keeps what it has, a
        /// shrunk queue keeps one value.
        /// </summary>
        [TestCase(2u, true)]
        [TestCase(5u, true)]
        [TestCase(2u, false)]
        [Property("Compliance", "Monitor MinQueueSize_02 | 011")]
        [Property("Compliance", "Monitor MinQueueSize_05 | 006")]
        [Property("Compliance", "Monitor MinQueueSize_05 | 007")]
        [Property("Compliance", "Monitor MinQueueSize_10 | 004")]
        [Property("Compliance", "Monitor MinQueueSize_10 | 005")]
        public async Task ModifyQueueSizesWithQueuedValuesAsync(uint larger, bool discardOldest)
        {
            NodeId first = N("Scalar_Static_Int32");
            NodeId second = N("Scalar_Static_UInt32");
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 5000, maxKeepAliveCount: 2)
                .ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId,
                ValueItem(first, 1, queueSize: 1, discardOldest: discardOldest),
                ValueItem(second, 2, queueSize: larger, discardOldest: discardOldest)).ConfigureAwait(false);
            await DrainInitialAsync(m_session, 2).ConfigureAwait(false);

            for (int ii = 1; ii <= (int)larger + 1; ii++)
            {
                await m_session.WriteValueAsync(first, new DataValue(new Variant(ii))).ConfigureAwait(false);
                await m_session.WriteValueAsync(second, new DataValue(new Variant((uint)ii))).ConfigureAwait(false);
                await ComplianceExtensions.DelayAsync(20).ConfigureAwait(false);
            }

            ModifyMonitoredItemsResponse modified = await m_session.ModifyItemsAsync(
                subscriptionId,
                new MonitoredItemModifyRequest
                {
                    MonitoredItemId = created.Results[0].MonitoredItemId,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = 1,
                        SamplingInterval = 0,
                        QueueSize = larger,
                        DiscardOldest = discardOldest
                    }
                },
                new MonitoredItemModifyRequest
                {
                    MonitoredItemId = created.Results[1].MonitoredItemId,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = 2,
                        SamplingInterval = 0,
                        QueueSize = 1,
                        DiscardOldest = discardOldest
                    }
                }).ConfigureAwait(false);
            Assert.That(modified.Results[0].RevisedQueueSize, Is.EqualTo(larger));
            Assert.That(modified.Results[1].RevisedQueueSize, Is.EqualTo(1u));

            PublishResult result = await m_session.PublishUntilAsync(r => r.ForHandle(1).Any() && r.ForHandle(2).Any())
                .ConfigureAwait(false);
            Assert.That(result.ForHandle(1).Count(), Is.EqualTo(1));
            Assert.That(result.ForHandle(2).Count(), Is.EqualTo(1));
        }

        /// <summary>
        /// Three values written at the sampling rate of a third of the publishing interval
        /// are all delivered by one Publish.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor MinQueueSize_05 | 002")]
        public async Task ValuesWrittenAtTheSamplingRateAreQueuedAsync()
        {
            NodeId nodeId = N("Scalar_Static_Int32");
            CreateSubscriptionResponse subscription = await m_session
                .CreateSubscriptionResponseAsync(publishingInterval: 1500, maxNotificationsPerPublish: 0)
                .ConfigureAwait(false);
            double sampling = subscription.RevisedPublishingInterval / 3;
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscription.SubscriptionId, ValueItem(nodeId, 1, samplingInterval: sampling, queueSize: 3))
                .ConfigureAwait(false);
            await DrainInitialAsync(m_session, 1).ConfigureAwait(false);
            await WriteIntsAsync(m_session, nodeId, [31, 32, 33], (int)created.Results[0].RevisedSamplingInterval + 50)
                .ConfigureAwait(false);
            PublishResult result = await m_session.PublishUntilAsync(r => r.ForHandle(1).Count() >= 3).ConfigureAwait(false);
            Assert.That(IntValues(result.ForHandle(1)), Is.EqualTo(new[] { 31, 32, 33 }));
        }

        /// <summary>
        /// The server clock with a queue of two, sampled at 500 ms and published at 1000 ms;
        /// after the queue is reduced to one each Publish carries one value.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor MinQueueSize_02 | 014")]
        public async Task ReduceTheQueueOfTheServerClockAsync()
        {
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 1000).ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId, ValueItem(VariableIds.Server_ServerStatus_CurrentTime, 1, samplingInterval: 500, queueSize: 2))
                .ConfigureAwait(false);
            ModifyMonitoredItemsResponse modified = await m_session.ModifyItemsAsync(
                subscriptionId,
                new MonitoredItemModifyRequest
                {
                    MonitoredItemId = created.Results[0].MonitoredItemId,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = 1,
                        SamplingInterval = 500,
                        QueueSize = 1,
                        DiscardOldest = true
                    }
                }).ConfigureAwait(false);
            Assert.That(modified.Results[0].RevisedQueueSize, Is.EqualTo(1u));
            await DrainInitialAsync(m_session, 1).ConfigureAwait(false);

            // every consumed response is checked; its acknowledgement travels with the next request.
            for (int ii = 0; ii < 6; ii++)
            {
                PublishResult single = await m_session.PublishUntilAsync(_ => true).ConfigureAwait(false);
                Assert.That(single.ForHandle(1).Count(), Is.LessThanOrEqualTo(1));
            }
        }

        /// <summary>
        /// Monitored items on every attribute but the Value: one notification each, and
        /// attributes the node class does not have are rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor QueueSize_1 | 004")]
        [Property("Compliance", "Monitor Basic | 034")]
        public async Task MonitorAllNonValueAttributesAsync()
        {
            uint[] attributes =
            [
                Attributes.NodeId, Attributes.NodeClass, Attributes.BrowseName, Attributes.DisplayName,
                Attributes.Description, Attributes.WriteMask, Attributes.UserWriteMask, Attributes.DataType,
                Attributes.ValueRank, Attributes.ArrayDimensions, Attributes.AccessLevel, Attributes.UserAccessLevel,
                Attributes.MinimumSamplingInterval, Attributes.Historizing, Attributes.IsAbstract,
                Attributes.Symmetric, Attributes.InverseName, Attributes.ContainsNoLoops, Attributes.EventNotifier,
                Attributes.Executable, Attributes.UserExecutable
            ];
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId,
                attributes.Select((a, ii) => ValueItem(N("Scalar_Static_Int32"), (uint)ii + 1, attributeId: a)).ToArray())
                .ConfigureAwait(false);
            var good = new List<uint>();
            for (int ii = 0; ii < attributes.Length; ii++)
            {
                bool variableAttribute = attributes[ii] <= Attributes.Historizing && attributes[ii] != Attributes.IsAbstract &&
                    attributes[ii] != Attributes.Symmetric && attributes[ii] != Attributes.InverseName &&
                    attributes[ii] != Attributes.ContainsNoLoops && attributes[ii] != Attributes.EventNotifier;
                if (variableAttribute)
                {
                    Assert.That(created.Results[ii].StatusCode, Is.EqualTo(StatusCodes.Good),
                        Attributes.GetBrowseName(attributes[ii]));
                    good.Add((uint)ii + 1);
                }
                else
                {
                    Assert.That(created.Results[ii].StatusCode, Is.EqualTo(StatusCodes.BadAttributeIdInvalid),
                        Attributes.GetBrowseName(attributes[ii]));
                }
            }
            PublishResult result = await DrainInitialAsync(m_session, good.Count).ConfigureAwait(false);
            PublishResult followUp = await m_session.PublishUntilAsync(r => r.KeepAlives >= 1, 3000).ConfigureAwait(false);
            Assert.That(followUp.DataChanges, Is.Empty, "repeated attribute notifications");
            foreach (uint handle in good)
            {
                Assert.That(result.ForHandle(handle).Count(), Is.EqualTo(1), Attributes.GetBrowseName(attributes[handle - 1]));
            }
        }

        /// <summary>
        /// An event queue keeps the configured number of events; the Server object with a
        /// MaxUInt32 queue size gets a revised queue that holds a burst of events.
        /// </summary>
        [TestCase(1u)]
        [TestCase(2u)]
        [TestCase(10u)]
        [Property("Compliance", "Monitor QueueSize_1 | 006")]
        [Property("Compliance", "Monitor MinQueueSize_02 | 013")]
        [Property("Compliance", "Monitor MinQueueSize_10 | 006")]
        [Property("Compliance", "Monitor QueueSize_ServerMax | 003")]
        public async Task EventQueueOverflowAsync(uint queueSize)
        {
            string message = UniqueMessage("EventQueue");
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 1000).ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session
                .CreateItemsAsync(subscriptionId, EventItem(1, EventFilterFor(message), queueSize: queueSize == 1 ? 2u : queueSize))
                .ConfigureAwait(false);
            Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            uint revised = created.Results[0].RevisedQueueSize;
            if (queueSize == 1)
            {
                // QueueSize_1 006: created with two, modified to one.
                ModifyMonitoredItemsResponse modified = await m_session.ModifyItemsAsync(
                    subscriptionId,
                    new MonitoredItemModifyRequest
                    {
                        MonitoredItemId = created.Results[0].MonitoredItemId,
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = 1,
                            QueueSize = 1,
                            DiscardOldest = true,
                            Filter = new ExtensionObject(EventFilterFor(message))
                        }
                    }).ConfigureAwait(false);
                Assert.That(modified.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                revised = modified.Results[0].RevisedQueueSize;
            }
            Assert.That(revised, Is.GreaterThanOrEqualTo(queueSize));
            TestContext.Out.WriteLine("Requested event queue {0}, revised {1}", queueSize, revised);

            // a publish during the burst would make room for more events than the queue holds.
            await m_session.SetPublishingModeAsync(false, subscriptionId).ConfigureAwait(false);
            for (int ii = 0; ii < (int)Math.Min(revised, 1000u) + 5; ii++)
            {
                RaiseSystemEvent(message);
            }
            await WaitUntilEventsAreQueuedAsync().ConfigureAwait(false);
            await m_session.SetPublishingModeAsync(true, subscriptionId).ConfigureAwait(false);
            PublishResult result = await m_session.PublishUntilAsync(r => r.Events.Count > 0 && r.KeepAlives >= 1, 15000)
                .ConfigureAwait(false);
            int matching = result.EventsForHandle(1).Count(e =>
                e.EventFields.Count > 2 &&
                e.EventFields[2].TryGetValue(out LocalizedText text) && text.Text == message);
            Assert.That(matching, Is.InRange((int)Math.Max(1, Math.Min(revised, 1005u) - 1), (int)Math.Min(revised, 1005u)));

            // the Server object delivers its events in order, but in the background: once a
            // later event has arrived, the burst is in the queue.
            async Task WaitUntilEventsAreQueuedAsync()
            {
                string marker = UniqueMessage("EventQueueMarker");
                uint markerSubscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
                CreateMonitoredItemsResponse markerItem = await m_session
                    .CreateItemsAsync(markerSubscriptionId, EventItem(2, EventFilterFor(marker), queueSize: 10))
                    .ConfigureAwait(false);
                Assert.That(markerItem.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                RaiseSystemEvent(marker);
                PublishResult markers = await m_session
                    .PublishUntilAsync(r => r.EventsForHandle(2).Any(), 30000)
                    .ConfigureAwait(false);
                Assert.That(markers.EventsForHandle(2).Count(), Is.EqualTo(1));
                await m_session.DeleteSubscriptionsAsync(markerSubscriptionId).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Server object event items with a MaxUInt32 queue size: the queue is revised, a burst
        /// of events that fits is delivered completely over as many Publish calls as needed.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor QueueSize_ServerMax | 001")]
        [Property("Compliance", "Monitor QueueSize_ServerMax | 002")]
        public async Task ServerMaxEventQueueAsync()
        {
            string message = UniqueMessage("ServerMax");
            uint subscriptionId = await m_session
                .CreateSubscriptionAsync(publishingInterval: 500, maxNotificationsPerPublish: uint.MaxValue)
                .ConfigureAwait(false);
            CreateMonitoredItemsResponse created = await m_session
                .CreateItemsAsync(subscriptionId, EventItem(1, EventFilterFor(message), queueSize: uint.MaxValue))
                .ConfigureAwait(false);
            Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            uint revised = created.Results[0].RevisedQueueSize;
            Assert.That(revised, Is.GreaterThan(1u).And.LessThan(uint.MaxValue));

            int burst = (int)Math.Min(revised, 1000u);
            for (int ii = 0; ii < burst; ii++)
            {
                RaiseSystemEvent(message);
            }
            PublishResult result = await m_session
                .PublishUntilAsync(r => r.EventsForHandle(1).Count() >= burst, 30000).ConfigureAwait(false);
            Assert.That(result.EventsForHandle(1).Count(), Is.EqualTo(burst));
        }

        /// <summary>
        /// Absolute deadband with the Status, StatusValue and StatusValueTimestamp triggers.
        /// </summary>
        [TestCase(DataChangeTrigger.Status)]
        [TestCase(DataChangeTrigger.StatusValue)]
        [TestCase(DataChangeTrigger.StatusValueTimestamp)]
        [Property("Compliance", "Monitored Items Deadband Filter | 019")]
        [Property("Compliance", "Monitored Items Deadband Filter | 020")]
        [Property("Compliance", "Monitored Items Deadband Filter | 021")]
        public async Task DeadbandWithDataChangeTriggersAsync(DataChangeTrigger trigger)
        {
            NodeId nodeId = N("Scalar_Static_Double");
            await m_session.WriteValueAsync(nodeId, new DataValue(new Variant(100.0))).ConfigureAwait(false);
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            var filter = new DataChangeFilter
            {
                Trigger = trigger,
                DeadbandType = (uint)DeadbandType.Absolute,
                DeadbandValue = 10
            };
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId, ValueItem(nodeId, 1, queueSize: 10, filter: new ExtensionObject(filter)))
                .ConfigureAwait(false);
            Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            await DrainInitialAsync(m_session, 1).ConfigureAwait(false);

            // +20, -11, +10, -1 relative to the last reported value.
            double[] writes = [120, 109, 119, 118];
            foreach (double value in writes)
            {
                await m_session.WriteValueAsync(nodeId, new DataValue(new Variant(value))).ConfigureAwait(false);
                await ComplianceExtensions.DelayAsync(150).ConfigureAwait(false);
            }
            PublishResult result = await m_session.PublishUntilAsync(r => r.KeepAlives >= 1, 3000).ConfigureAwait(false);
            double[] received = result.ForHandle(1)
                .Select(i => i.Value.WrappedValue.TryGetValue(out double d) ? d : double.NaN)
                .ToArray();
            if (trigger == DataChangeTrigger.Status)
            {
                Assert.That(received, Is.Empty, "a Status trigger ignores value changes");
            }
            else
            {
                Assert.That(received, Is.EqualTo(new[] { 120.0, 109.0 }), "deadband 10 passes +20 and -11 only");
            }
        }

        /// <summary>
        /// Absolute deadband with an IndexRange of two dimensions on a matrix: changes outside the
        /// range report nothing.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitored Items Deadband Filter | 017")]
        public async Task DeadbandOnAMatrixRangeAsync()
        {
            NodeId nodeId = N("Scalar_Static_Arrays2D_Int32");
            DataValue initial = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            var filter = new DataChangeFilter
            {
                Trigger = DataChangeTrigger.StatusValue,
                DeadbandType = (uint)DeadbandType.Absolute,
                DeadbandValue = 10
            };
            CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                subscriptionId, ValueItem(nodeId, 1, indexRange: "0:1,3:4", filter: new ExtensionObject(filter)))
                .ConfigureAwait(false);
            Assert.That(created.Results[0].StatusCode, Is.AnyOf(StatusCodes.Good, StatusCodes.BadFilterNotAllowed));
            if (created.Results[0].StatusCode != StatusCodes.Good)
            {
                return;
            }
            await DrainInitialAsync(m_session, 1).ConfigureAwait(false);
            try
            {
                // element [2,2] is not covered by the range.
                foreach (int delta in new[] { 11, 5, -11 })
                {
                    StatusCode status = await m_session.WriteValueAsync(nodeId,
                        new DataValue(new Variant(new[] { 1000 + delta }.ToArrayOf().ToMatrix(1, 1))), "2,2")
                        .ConfigureAwait(false);
                    Assert.That(status, Is.EqualTo(StatusCodes.Good));
                }
                PublishResult result = await m_session.PublishUntilAsync(r => r.KeepAlives >= 1, 3000).ConfigureAwait(false);
                Assert.That(result.ForHandle(1), Is.Empty);
            }
            finally
            {
                StatusCode restored = await m_session.WriteValueAsync(nodeId, new DataValue(initial.WrappedValue))
                    .ConfigureAwait(false);
                Assert.That(restored, Is.EqualTo(StatusCodes.Good), "restore");
            }
        }
    }
}
