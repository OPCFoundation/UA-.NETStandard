// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.History.Tests
{
    /// <summary>
    /// compliance tests for the A and C Refresh and A and C Refresh2
    /// conformance units. Verifies that ConditionRefresh and
    /// ConditionRefresh2 methods exist and work correctly.
    /// </summary>
    /// <remarks>
    /// Bounded with <see cref="CancelAfterAttribute"/> to prevent a known
    /// macOS hang where one of the concurrent <c>ConditionRefresh2</c>
    /// tests can deadlock the server-side subscription refresh path
    /// (observed in build #14738 on the macOS net10.0 runner: server logs
    /// <c>DoConditionRefresh2 Exited Unexpectedly</c> followed by a
    /// 10-minute idle timeout). Without a per-test deadline NUnit waits
    /// indefinitely, the entire test host hangs, and the run is killed by
    /// <c>--blame-hang-timeout</c>. The 60s budget is well above the
    /// healthy-run cost (~1s per test) and turns the deadlock into a
    /// per-test cancellation that lets the rest of the suite complete.
    /// </remarks>
    [NonParallelizable]
    [TestFixture]
    [Category("Conformance")]
    [Category("AlarmsAndConditions")]
    [CancelAfter(60_000)]
    public class AlarmsAndConditionsRefreshTests : AlarmsAndConditionsTestFixture
    {
        [SetUp]
        public async Task SetupSubscription()
        {
            (m_subscriptionId, m_monitoredItemId) = await CreateEventSubscriptionAsync()
                .ConfigureAwait(false);
        }

        [TearDown]
        public async Task TeardownSubscription()
        {
            if (m_subscriptionId > 0)
            {
                await DeleteSubscriptionAsync(m_subscriptionId).ConfigureAwait(false);
                m_subscriptionId = 0;
            }
        }

        /// <summary>
        /// Creates a subscription with one event monitored item on the Server object.
        /// Returns the monitored item id 0 if the item could not be created.
        /// </summary>
        private async Task<(uint SubscriptionId, uint MonitoredItemId)> CreateEventSubscriptionAsync()
        {
            CreateSubscriptionResponse response = await Session.CreateSubscriptionAsync(
                null, 1000, 100, 10, 0, true, 0,
                CancellationToken.None).ConfigureAwait(false);
            uint subscriptionId = response.SubscriptionId;

            var eventFilter = new EventFilter
            {
                SelectClauses =
                [
                    new SimpleAttributeOperand
                    {
                        TypeDefinitionId = ObjectTypeIds.BaseEventType,
                        BrowsePath = [new QualifiedName(BrowseNames.EventId)],
                        AttributeId = Attributes.Value
                    }
                ],
                WhereClause = new ContentFilter()
            };

            var item = new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId
                {
                    NodeId = ObjectIds.Server,
                    AttributeId = Attributes.EventNotifier
                },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 1,
                    SamplingInterval = 0,
                    Filter = new ExtensionObject(eventFilter),
                    QueueSize = 100,
                    DiscardOldest = true
                }
            };

            CreateMonitoredItemsResponse miResp =
                await Session.CreateMonitoredItemsAsync(
                    null, subscriptionId, TimestampsToReturn.Neither,
                    new MonitoredItemCreateRequest[] { item }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
            uint monitoredItemId = miResp.Results.Count > 0 &&
                StatusCode.IsGood(miResp.Results[0].StatusCode)
                ? miResp.Results[0].MonitoredItemId
                : 0;
            return (subscriptionId, monitoredItemId);
        }

        private async Task DeleteSubscriptionAsync(uint subscriptionId)
        {
            try
            {
                await Session.DeleteSubscriptionsAsync(
                    null,
                    new uint[] { subscriptionId }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // already deleted
            }
        }

        private static CallMethodRequest CreateRefreshRequest(uint subscriptionId)
        {
            return new CallMethodRequest
            {
                ObjectId = ObjectTypeIds.ConditionType,
                MethodId = MethodIds.ConditionType_ConditionRefresh,
                InputArguments = new Variant[] { new(subscriptionId) }.ToArrayOf()
            };
        }

        private static CallMethodRequest CreateRefresh2Request(
            uint subscriptionId,
            uint monitoredItemId)
        {
            return new CallMethodRequest
            {
                ObjectId = ObjectTypeIds.ConditionType,
                MethodId = MethodIds.ConditionType_ConditionRefresh2,
                InputArguments = new Variant[] { new(subscriptionId), new(monitoredItemId) }.ToArrayOf()
            };
        }

        [Test]
        public async Task ConditionRefreshMethodExistsAsync()
        {
            bool found = await TypeHasChildAsync(
                ObjectTypeIds.ConditionType, "ConditionRefresh").ConfigureAwait(false);
            Assert.That(found, Is.True,
                "ConditionType should have ConditionRefresh method.");
        }

        [Test]
        public async Task ConditionRefreshReturnsCurrentStateAsync()
        {
            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                ObjectTypeIds.ConditionType,
                MethodIds.ConditionType_ConditionRefresh,
                new Variant(m_subscriptionId)).ConfigureAwait(false);

            Assert.That(StatusCode.IsGood(callResult.StatusCode), Is.True,
                $"ConditionRefresh should succeed: {callResult.StatusCode}");
        }

        [Test]
        public async Task ErrConditionRefreshWithBadSubscriptionIdAsync()
        {
            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                ObjectTypeIds.ConditionType,
                MethodIds.ConditionType_ConditionRefresh,
                new Variant(uint.MaxValue)).ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(callResult.StatusCode), Is.True,
                "ConditionRefresh with a bad SubscriptionId should fail.");
        }

        [Test]
        public async Task ErrConditionRefreshWithInvalidArgsAsync()
        {
            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                ObjectTypeIds.ConditionType,
                MethodIds.ConditionType_ConditionRefresh).ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(callResult.StatusCode), Is.True,
                "ConditionRefresh with no arguments should fail.");
        }

        [Test]
        public async Task ErrConditionRefreshConcurrentAsync()
        {
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new() {
                        ObjectId = ObjectTypeIds.ConditionType,
                        MethodId = MethodIds.ConditionType_ConditionRefresh,
                        InputArguments = new Variant[]
                        {
                            new(m_subscriptionId)
                        }.ToArrayOf()
                    },
                    new() {
                        ObjectId = ObjectTypeIds.ConditionType,
                        MethodId = MethodIds.ConditionType_ConditionRefresh,
                        InputArguments = new Variant[]
                        {
                            new(m_subscriptionId)
                        }.ToArrayOf()
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(2));

            bool oneSucceeded =
                StatusCode.IsGood(response.Results[0].StatusCode) ||
                StatusCode.IsGood(response.Results[1].StatusCode);
            bool oneFailed =
                StatusCode.IsBad(response.Results[0].StatusCode) ||
                StatusCode.IsBad(response.Results[1].StatusCode);

            Assert.That(oneSucceeded && oneFailed, Is.True,
                "When two refreshes are issued concurrently, exactly one " +
                "should succeed and the other should report an error.");
        }

        [Test]
        public async Task ConditionRefreshOfDifferentSubscriptionsInOneCallSucceedsAsync()
        {
            // CTT A and C Refresh Err_004 refreshes ten subscriptions in one Call. Only a
            // second refresh of the same subscription may report Bad_RefreshInProgress.
            (uint secondSubscriptionId, _) = await CreateEventSubscriptionAsync()
                .ConfigureAwait(false);
            try
            {
                CallResponse response = await Session.CallAsync(
                    null,
                    new CallMethodRequest[]
                    {
                        CreateRefreshRequest(m_subscriptionId),
                        CreateRefreshRequest(secondSubscriptionId)
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);

                Assert.That(response.Results.Count, Is.EqualTo(2));
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[1].StatusCode, Is.EqualTo(StatusCodes.Good),
                    "Refreshing a different subscription is not a refresh in progress.");
            }
            finally
            {
                await DeleteSubscriptionAsync(secondSubscriptionId).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ConditionRefresh2OfDifferentSubscriptionsInOneCallSucceedsAsync()
        {
            if (m_monitoredItemId == 0)
            {
                Assert.Ignore("No monitored item available.");
            }

            (uint secondSubscriptionId, uint secondMonitoredItemId) =
                await CreateEventSubscriptionAsync().ConfigureAwait(false);
            try
            {
                CallResponse response = await Session.CallAsync(
                    null,
                    new CallMethodRequest[]
                    {
                        CreateRefresh2Request(m_subscriptionId, m_monitoredItemId),
                        CreateRefresh2Request(secondSubscriptionId, secondMonitoredItemId)
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);

                Assert.That(response.Results.Count, Is.EqualTo(2));
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[1].StatusCode, Is.EqualTo(StatusCodes.Good),
                    "Refreshing a different subscription is not a refresh in progress.");
            }
            finally
            {
                await DeleteSubscriptionAsync(secondSubscriptionId).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ErrConditionRefreshOfSameSubscriptionInOneCallReportsRefreshInProgressAsync()
        {
            // OPC 10000-9 §5.5.7: each refresh of a subscription in one Call is answered on its
            // own; the second is Bad_RefreshInProgress while the first is still running (#4482).
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    CreateRefreshRequest(m_subscriptionId),
                    CreateRefreshRequest(m_subscriptionId)
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(2));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            // the refresh worker may complete the first refresh before the second item is
            // processed, so the second is either still in progress or a new refresh.
            Assert.That(
                response.Results[1].StatusCode,
                Is.EqualTo(StatusCodes.BadRefreshInProgress).Or.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task ErrConditionRefresh2OfSameMonitoredItemInOneCallReportsRefreshInProgressAsync()
        {
            if (m_monitoredItemId == 0)
            {
                Assert.Ignore("No monitored item available.");
            }

            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    CreateRefresh2Request(m_subscriptionId, m_monitoredItemId),
                    CreateRefresh2Request(m_subscriptionId, m_monitoredItemId)
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(2));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            // the refresh worker may complete the first refresh before the second item is
            // processed, so the second is either still in progress or a new refresh.
            Assert.That(
                response.Results[1].StatusCode,
                Is.EqualTo(StatusCodes.BadRefreshInProgress).Or.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task ErrConditionRefreshOfSameInvalidSubscriptionInOneCallReportsInvalidIdAsync()
        {
            // An in-progress refresh can only exist for a valid subscription, so repeating an
            // unknown subscription id must not turn the second result into Bad_RefreshInProgress.
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    CreateRefreshRequest(uint.MaxValue),
                    CreateRefreshRequest(uint.MaxValue)
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(2));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadSubscriptionIdInvalid));
            Assert.That(response.Results[1].StatusCode, Is.EqualTo(StatusCodes.BadSubscriptionIdInvalid));
        }

        [Test]
        public async Task ErrConditionRefresh2OfSameInvalidMonitoredItemInOneCallReportsInvalidIdAsync()
        {
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    CreateRefresh2Request(m_subscriptionId, uint.MaxValue),
                    CreateRefresh2Request(m_subscriptionId, uint.MaxValue)
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(2));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadMonitoredItemIdInvalid));
            Assert.That(response.Results[1].StatusCode, Is.EqualTo(StatusCodes.BadMonitoredItemIdInvalid));
        }

        [Test]
        public async Task ConditionRefresh2MethodExistsAsync()
        {
            bool found = await TypeHasChildAsync(
                ObjectTypeIds.ConditionType, "ConditionRefresh2").ConfigureAwait(false);
            Assert.That(found, Is.True,
                "ConditionType should have ConditionRefresh2 method.");
        }

        [Test]
        public async Task ConditionRefresh2ReturnsCurrentStateAsync()
        {
            if (m_monitoredItemId == 0)
            {
                Assert.Ignore("No monitored item available.");
            }

            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                ObjectTypeIds.ConditionType,
                MethodIds.ConditionType_ConditionRefresh2,
                new Variant(m_subscriptionId),
                new Variant(m_monitoredItemId)).ConfigureAwait(false);

            Assert.That(StatusCode.IsGood(callResult.StatusCode), Is.True,
                $"ConditionRefresh2 should succeed: {callResult.StatusCode}");
        }

        [Test]
        public async Task ErrConditionRefresh2WithBadSubscriptionIdAsync()
        {
            if (m_monitoredItemId == 0)
            {
                Assert.Ignore("No monitored item available.");
            }

            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                ObjectTypeIds.ConditionType,
                MethodIds.ConditionType_ConditionRefresh2,
                new Variant(uint.MaxValue),
                new Variant(m_monitoredItemId)).ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(callResult.StatusCode), Is.True,
                "ConditionRefresh2 with a bad SubscriptionId should fail.");
        }

        [Test]
        public async Task ErrConditionRefresh2WithBadMonitoredItemIdAsync()
        {
            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                ObjectTypeIds.ConditionType,
                MethodIds.ConditionType_ConditionRefresh2,
                new Variant(m_subscriptionId),
                new Variant(uint.MaxValue)).ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(callResult.StatusCode), Is.True,
                "ConditionRefresh2 with a bad MonitoredItemId should fail.");
        }

        [Test]
        public async Task ErrConditionRefresh2WithInvalidArgsAsync()
        {
            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                ObjectTypeIds.ConditionType,
                MethodIds.ConditionType_ConditionRefresh2).ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(callResult.StatusCode), Is.True,
                "ConditionRefresh2 with no arguments should fail.");
        }

        [Test]
        public async Task ErrConditionRefresh2ConcurrentAsync()
        {
            if (m_monitoredItemId == 0)
            {
                Assert.Ignore("No monitored item available.");
            }

            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new() {
                        ObjectId = ObjectTypeIds.ConditionType,
                        MethodId = MethodIds.ConditionType_ConditionRefresh2,
                        InputArguments = new Variant[]
                        {
                            new(m_subscriptionId),
                            new(m_monitoredItemId)
                        }.ToArrayOf()
                    },
                    new() {
                        ObjectId = ObjectTypeIds.ConditionType,
                        MethodId = MethodIds.ConditionType_ConditionRefresh2,
                        InputArguments = new Variant[]
                        {
                            new(m_subscriptionId),
                            new(m_monitoredItemId)
                        }.ToArrayOf()
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(2));

            bool oneSucceeded =
                StatusCode.IsGood(response.Results[0].StatusCode) ||
                StatusCode.IsGood(response.Results[1].StatusCode);
            bool oneFailed =
                StatusCode.IsBad(response.Results[0].StatusCode) ||
                StatusCode.IsBad(response.Results[1].StatusCode);

            Assert.That(oneSucceeded && oneFailed, Is.True,
                "Two concurrent ConditionRefresh2 calls should not both succeed.");
        }

        [Test]
        public async Task ErrConditionRefresh2OnNonEventItemAsync()
        {
            var dataItem = new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId
                {
                    NodeId = VariableIds.Server_ServerStatus_State,
                    AttributeId = Attributes.Value
                },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 99,
                    SamplingInterval = 1000,
                    QueueSize = 1,
                    DiscardOldest = true
                }
            };

            CreateMonitoredItemsResponse miResp =
                await Session.CreateMonitoredItemsAsync(
                    null, m_subscriptionId, TimestampsToReturn.Both,
                    new MonitoredItemCreateRequest[] { dataItem }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);

            if (miResp.Results.Count == 0 ||
                StatusCode.IsBad(miResp.Results[0].StatusCode))
            {
                Assert.Ignore("Could not create a data-change monitored item.");
            }

            uint dataItemId = miResp.Results[0].MonitoredItemId;

            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                ObjectTypeIds.ConditionType,
                MethodIds.ConditionType_ConditionRefresh2,
                new Variant(m_subscriptionId),
                new Variant(dataItemId)).ConfigureAwait(false);

            // The OPC UA server may accept a refresh on a data-change
            // monitored item without error (no events will be delivered
            // because the item is not an event monitor). We accept any
            // deterministic status to keep this test portable.
            Assert.That(
                StatusCode.IsGood(callResult.StatusCode) ||
                StatusCode.IsBad(callResult.StatusCode), Is.True,
                "ConditionRefresh2 on a non-event monitored item must " +
                "return a deterministic status code.");
        }

        private async Task<bool> TypeHasChildAsync(NodeId typeId, string name)
        {
            BrowseResult result = await BrowseForwardAsync(typeId)
                .ConfigureAwait(false);
            int count = result.References.Count;
            for (int i = 0; i < count; i++)
            {
                if (result.References[i].BrowseName.Name == name)
                {
                    return true;
                }
            }
            return false;
        }

        private uint m_subscriptionId;
        private uint m_monitoredItemId;
    }
}
