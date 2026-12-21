// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) for the CUs "Base Info Diagnostics" and
    /// "Base Info GetMonitoredItems Method": the EnabledFlag, the
    /// SubscriptionDiagnostics of a subscription driven by raw Publish and
    /// SetPublishingMode calls, and the error cases of GetMonitoredItems.
    /// </summary>
    /// <remarks>
    /// The fixture has its own server; 018 toggles the EnabledFlag and restores it.
    /// </remarks>
    [TestFixture]
    [Category("Conformance")]
    [Category("BaseInfoDiagnostics")]
    [NonParallelizable]
    public class BaseInfoDiagnosticsComplianceTests : BaseInfoComplianceTestBase
    {
        private const string DiagnosticsCu = "Base Info Diagnostics";
        private const string GetMonitoredItemsCu = "Base Info GetMonitoredItems Method";

        // ----------------------------------------------------------------
        // Base Info Diagnostics
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", DiagnosticsCu + " | 000")]
        public async Task EnabledFlagAccessLevelAsync()
        {
            DataValue accessLevel = await ReadAsync(
                VariableIds.Server_ServerDiagnostics_EnabledFlag, Attributes.AccessLevel).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(accessLevel.StatusCode), Is.True);
            byte level = accessLevel.WrappedValue.GetByte();
            Assert.That(level & AccessLevels.CurrentRead, Is.Not.Zero, "EnabledFlag must be readable.");

            DataValue value = await ReadAsync(VariableIds.Server_ServerDiagnostics_EnabledFlag).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out bool enabled), Is.True);
            // Diagnostics are supported: the flag is writable (by an administrator) or reads TRUE.
            Assert.That((level & AccessLevels.CurrentWrite) != 0 || enabled, Is.True,
                "A read-only EnabledFlag with value FALSE means diagnostics are not supported.");
            Assert.That(enabled, Is.True, "The fixture enables the server diagnostics.");
        }

        [Test]
        [Property("Compliance", DiagnosticsCu + " | 006")]
        [Property("Compliance", DiagnosticsCu + " | 007")]
        public async Task SubscriptionAppearsInSubscriptionDiagnosticsArrayAsync()
        {
            ISession admin = await ConnectAsAdminAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                // 006: subscription and a static monitored item with default parameters
                subscriptionId = await CreateSubscriptionWithItemAsync(admin).ConfigureAwait(false);

                // 007: the SubscriptionDiagnosticsArray describes it
                SubscriptionDiagnosticsDataType diagnostics = await ReadDiagnosticsAsync(admin, subscriptionId)
                    .ConfigureAwait(false);
                Assert.That(diagnostics.SessionId, Is.EqualTo(admin.SessionId));
                Assert.That(diagnostics.PublishingEnabled, Is.True);
                Assert.That(diagnostics.PublishingInterval, Is.GreaterThan(0));
                Assert.That(diagnostics.MonitoredItemCount, Is.EqualTo(1u));
                Assert.That(diagnostics.DisabledMonitoredItemCount, Is.Zero);
                Assert.That(diagnostics.MaxLifetimeCount, Is.GreaterThanOrEqualTo(3 * diagnostics.MaxKeepAliveCount));

                DataValue array = await ReadAsync(
                    VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray, Attributes.Value, admin)
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(array.StatusCode), Is.True, $"{array.StatusCode}");
                Assert.That(array.WrappedValue.TryGetValue(out ArrayOf<ExtensionObject> entries), Is.True);
                Assert.That(entries.ToArray()!.Any(e => e.TryGetValue(out SubscriptionDiagnosticsDataType? d) &&
                    d!.SubscriptionId == subscriptionId), Is.True,
                    "The array value must contain the new subscription.");
            }
            finally
            {
                await DeleteSubscriptionAsync(admin, subscriptionId).ConfigureAwait(false);
                await CloseAsync(admin).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", DiagnosticsCu + " | 008")]
        [Property("Compliance", DiagnosticsCu + " | 009")]
        public async Task PublishUpdatesSubscriptionDiagnosticsAsync()
        {
            ISession admin = await ConnectAsAdminAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                subscriptionId = await CreateSubscriptionWithItemAsync(admin).ConfigureAwait(false);
                SubscriptionDiagnosticsDataType before = await ReadDiagnosticsAsync(admin, subscriptionId)
                    .ConfigureAwait(false);

                // 008: Publish returns the initial data change; the counters follow
                PublishResponse first = await PublishUntilDataAsync(admin, subscriptionId).ConfigureAwait(false);
                SubscriptionDiagnosticsDataType afterFirst = await ReadDiagnosticsAsync(admin, subscriptionId)
                    .ConfigureAwait(false);
                Assert.That(afterFirst.PublishRequestCount, Is.GreaterThan(before.PublishRequestCount));
                Assert.That(afterFirst.DataChangeNotificationsCount, Is.GreaterThan(before.DataChangeNotificationsCount));
                Assert.That(afterFirst.NotificationsCount, Is.GreaterThan(before.NotificationsCount));

                // 009: the first message is not acknowledged; after another Publish it
                // still counts as unacknowledged
                PublishResponse second = await PublishOnceAsync(admin).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(second.ResponseHeader.ServiceResult), Is.True);
                Assert.That(second.AvailableSequenceNumbers.ToArray()!,
                    Does.Contain(first.NotificationMessage.SequenceNumber));
                SubscriptionDiagnosticsDataType afterSecond = await ReadDiagnosticsAsync(admin, subscriptionId)
                    .ConfigureAwait(false);
                Assert.That(afterSecond.UnacknowledgedMessageCount, Is.GreaterThanOrEqualTo(1u),
                    "The unacknowledged first NotificationMessage must be counted.");
                Assert.That(afterSecond.PublishRequestCount, Is.GreaterThan(afterFirst.PublishRequestCount));
            }
            finally
            {
                await DeleteSubscriptionAsync(admin, subscriptionId).ConfigureAwait(false);
                await CloseAsync(admin).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", DiagnosticsCu + " | 010")]
        public async Task SetPublishingModeUpdatesSubscriptionDiagnosticsAsync()
        {
            ISession admin = await ConnectAsAdminAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                subscriptionId = await CreateSubscriptionWithItemAsync(admin).ConfigureAwait(false);

                await SetPublishingModeAsync(admin, subscriptionId, false).ConfigureAwait(false);
                SubscriptionDiagnosticsDataType disabled = await ReadDiagnosticsAsync(admin, subscriptionId)
                    .ConfigureAwait(false);
                Assert.That(disabled.PublishingEnabled, Is.False);
                Assert.That(disabled.DisableCount, Is.GreaterThanOrEqualTo(1u));

                await SetPublishingModeAsync(admin, subscriptionId, true).ConfigureAwait(false);
                SubscriptionDiagnosticsDataType enabled = await ReadDiagnosticsAsync(admin, subscriptionId)
                    .ConfigureAwait(false);
                Assert.That(enabled.PublishingEnabled, Is.True);
                Assert.That(enabled.EnableCount, Is.GreaterThan(disabled.EnableCount));
            }
            finally
            {
                await DeleteSubscriptionAsync(admin, subscriptionId).ConfigureAwait(false);
                await CloseAsync(admin).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", DiagnosticsCu + " | 018")]
        public async Task EnabledFlagReadAndToggleAsync()
        {
            ISession admin = await ConnectAsAdminAsync().ConfigureAwait(false);
            try
            {
                DataValue initial = await ReadAsync(
                    VariableIds.Server_ServerDiagnostics_EnabledFlag, Attributes.Value, admin).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(initial.StatusCode), Is.True);
                Assert.That(initial.WrappedValue.TryGetValue(out bool original), Is.True);
                Assert.That(original, Is.True);

                try
                {
                    // disabled
                    Assert.That(await WriteEnabledFlagAsync(admin, false).ConfigureAwait(false),
                        Is.EqualTo(StatusCodes.Good));
                    DataValue off = await ReadAsync(
                        VariableIds.Server_ServerDiagnostics_EnabledFlag, Attributes.Value, admin).ConfigureAwait(false);
                    Assert.That(off.WrappedValue.GetBoolean(), Is.False);
                }
                finally
                {
                    // enabled again: the summary counts sessions opened from now on
                    Assert.That(await WriteEnabledFlagAsync(admin, true).ConfigureAwait(false),
                        Is.EqualTo(StatusCodes.Good));
                }

                DataValue on = await ReadAsync(
                    VariableIds.Server_ServerDiagnostics_EnabledFlag, Attributes.Value, admin).ConfigureAwait(false);
                Assert.That(on.WrappedValue.GetBoolean(), Is.True);

                uint before = await ReadCumulatedSessionCountAsync(admin).ConfigureAwait(false);
                ISession aux = await OpenAuxSessionAsync().ConfigureAwait(false);
                await CloseAsync(aux).ConfigureAwait(false);
                uint after = await ReadCumulatedSessionCountAsync(admin).ConfigureAwait(false);
                Assert.That(after, Is.GreaterThan(before),
                    "CumulatedSessionCount must grow while diagnostics are enabled.");
            }
            finally
            {
                await CloseAsync(admin).ConfigureAwait(false);
            }
        }

        // ----------------------------------------------------------------
        // Base Info GetMonitoredItems Method
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", GetMonitoredItemsCu + " | 005")]
        public async Task GetMonitoredItemsWithInvalidSubscriptionIdAsync()
        {
            CallMethodResult result = await CallAsync(
                Session, ObjectIds.Server, MethodIds.Server_GetMonitoredItems, Variant.From(0x1234u))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadSubscriptionIdInvalid));
        }

        [Test]
        [Property("Compliance", GetMonitoredItemsCu + " | 007")]
        public async Task GetMonitoredItemsOfAnotherSessionIsDeniedAsync()
        {
            ISession other = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                subscriptionId = await CreateSubscriptionWithItemAsync(Session).ConfigureAwait(false);

                // the owning session gets its items
                CallMethodResult own = await CallAsync(
                    Session, ObjectIds.Server, MethodIds.Server_GetMonitoredItems, Variant.From(subscriptionId))
                    .ConfigureAwait(false);
                Assert.That(own.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(own.OutputArguments[0].GetUInt32Array().Count, Is.EqualTo(1));

                // a second session of the same user does not
                CallMethodResult result = await CallAsync(
                    other, ObjectIds.Server, MethodIds.Server_GetMonitoredItems, Variant.From(subscriptionId))
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }
            finally
            {
                await DeleteSubscriptionAsync(Session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(other).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", GetMonitoredItemsCu + " | Err-004")]
        public async Task GetMonitoredItemsOfAnotherUserIsDeniedAsync()
        {
            ISession user = await ConnectAsPlainUserAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                subscriptionId = await CreateSubscriptionWithItemAsync(user).ConfigureAwait(false);
                CallMethodResult result = await CallAsync(
                    Session, ObjectIds.Server, MethodIds.Server_GetMonitoredItems, Variant.From(subscriptionId))
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }
            finally
            {
                await DeleteSubscriptionAsync(user, subscriptionId).ConfigureAwait(false);
                await CloseAsync(user).ConfigureAwait(false);
            }
        }

        // ----------------------------------------------------------------
        // helpers
        // ----------------------------------------------------------------

        private async Task<uint> CreateSubscriptionWithItemAsync(ISession session)
        {
            CreateSubscriptionResponse subscription = await session.CreateSubscriptionAsync(
                null, 100, 100, 10, 0, true, 0, CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(subscription.ResponseHeader.ServiceResult), Is.True);

            CreateMonitoredItemsResponse items = await session.CreateMonitoredItemsAsync(
                null,
                subscription.SubscriptionId,
                TimestampsToReturn.Both,
                new MonitoredItemCreateRequest[]
                {
                    new()
                    {
                        ItemToMonitor = new ReadValueId
                        {
                            NodeId = ToNodeId(Client.TestFramework.Constants.ScalarStaticInt32),
                            AttributeId = Attributes.Value
                        },
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = 1,
                            SamplingInterval = -1,
                            QueueSize = 1,
                            DiscardOldest = true
                        }
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(items.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            return subscription.SubscriptionId;
        }

        private static async Task<SubscriptionDiagnosticsDataType> ReadDiagnosticsAsync(
            ISession session, uint subscriptionId)
        {
            BrowseResponse browse = await session.BrowseAsync(
                null, null, 0,
                new BrowseDescription[]
                {
                    new()
                    {
                        NodeId = VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HasComponent,
                        IncludeSubtypes = true,
                        NodeClassMask = (uint)NodeClass.Variable,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(browse.Results[0].StatusCode), Is.True);
            NodeId[] nodes = browse.Results[0].References.ToArray()!
                .Select(r => ExpandedNodeId.ToNodeId(r.NodeId, session.NamespaceUris))
                .ToArray();
            Assert.That(nodes, Is.Not.Empty, "SubscriptionDiagnosticsArray must have a component per subscription.");

            ReadResponse read = await session.ReadAsync(
                null, 0, TimestampsToReturn.Neither,
                nodes.Select(n => new ReadValueId { NodeId = n, AttributeId = Attributes.Value }).ToArray().ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            foreach (DataValue value in read.Results)
            {
                if (StatusCode.IsGood(value.StatusCode) &&
                    value.WrappedValue.TryGetValue(out ExtensionObject extension) &&
                    extension.TryGetValue(out SubscriptionDiagnosticsDataType? entry) &&
                    entry!.SubscriptionId == subscriptionId)
                {
                    return entry;
                }
            }
            Assert.Fail($"No SubscriptionDiagnostics for subscription {subscriptionId}.");
            return null!;
        }

        private static async Task<PublishResponse> PublishOnceAsync(ISession session)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await session.PublishAsync(null, default, cts.Token).ConfigureAwait(false);
        }

        private static async Task<PublishResponse> PublishUntilDataAsync(ISession session, uint subscriptionId)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(10))
            {
                PublishResponse response = await PublishOnceAsync(session).ConfigureAwait(false);
                if (response.SubscriptionId == subscriptionId &&
                    response.NotificationMessage.NotificationData.Count > 0)
                {
                    return response;
                }
            }
            Assert.Fail("No data change notification within 10 s.");
            return null!;
        }

        private static async Task SetPublishingModeAsync(ISession session, uint subscriptionId, bool enabled)
        {
            SetPublishingModeResponse response = await session.SetPublishingModeAsync(
                null, enabled, new uint[] { subscriptionId }.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));
        }

        private static async Task<StatusCode> WriteEnabledFlagAsync(ISession session, bool value)
        {
            WriteResponse response = await session.WriteAsync(
                null,
                new WriteValue[]
                {
                    new()
                    {
                        NodeId = VariableIds.Server_ServerDiagnostics_EnabledFlag,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(Variant.From(value))
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private async Task<uint> ReadCumulatedSessionCountAsync(ISession session)
        {
            DataValue dv = await ReadAsync(
                VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary_CumulatedSessionCount,
                Attributes.Value,
                session).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(dv.StatusCode), Is.True);
            return dv.WrappedValue.GetUInt32();
        }

        private static async Task DeleteSubscriptionAsync(ISession session, uint subscriptionId)
        {
            if (subscriptionId == 0)
            {
                return;
            }
            try
            {
                await session.DeleteSubscriptionsAsync(
                    null, new uint[] { subscriptionId }.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // best effort
            }
        }
    }
}
