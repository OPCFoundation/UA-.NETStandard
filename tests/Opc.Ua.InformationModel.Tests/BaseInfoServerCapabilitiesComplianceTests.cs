// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335, CU "Base Info Server Capabilities", old
    /// numbering) for the ServerCapabilities limits: history continuation points,
    /// MaxArrayLength / MaxStringLength / MaxByteStringLength and the
    /// OperationLimits of HistoryRead, HistoryUpdate, Call, AddNodes,
    /// CreateMonitoredItems and SetTriggering. Each request is filled up to the
    /// advertised limit (Good) and then one over it (Bad_TooManyOperations or a
    /// rejected encoding).
    /// </summary>
    /// <remarks>
    /// The fixture runs its own server with small encoding limits and few history
    /// continuation points so that requests at and over each limit stay well
    /// below the MaxMessageSize.
    /// </remarks>
    [TestFixture]
    [Category("Conformance")]
    [Category("BaseInfoServerCapabilities")]
    public class BaseInfoServerCapabilitiesComplianceTests : BaseInfoComplianceTestBase
    {
        private const int FixtureMaxArrayLength = 4096;
        private const int FixtureMaxStringLength = 65536;
        private const int FixtureMaxByteStringLength = 65536;
        private const int FixtureMaxHistoryContinuationPoints = 10;

        protected override void ConfigureServer(ApplicationConfiguration configuration)
        {
            configuration.TransportQuotas!.MaxArrayLength = FixtureMaxArrayLength;
            configuration.TransportQuotas.MaxStringLength = FixtureMaxStringLength;
            configuration.TransportQuotas.MaxByteStringLength = FixtureMaxByteStringLength;
            configuration.ServerConfiguration!.MaxHistoryContinuationPoints = FixtureMaxHistoryContinuationPoints;
            // let MaxArrayLength, not the smaller select clause limit, govern 005c
            configuration.ServerConfiguration.MaxSelectClauseParameters = FixtureMaxArrayLength;
        }

        [OneTimeSetUp]
        public void DisableClientBatching()
        {
            // The client splits requests that exceed the server's operation
            // limits; the over-limit cases must reach the server unsplit.
            var batched = (SessionClientBatched)Session;
            OperationLimits limits = batched.OperationLimits;
            limits.MaxNodesPerRead = 0;
            limits.MaxNodesPerWrite = 0;
            limits.MaxNodesPerBrowse = 0;
            limits.MaxNodesPerMethodCall = 0;
            limits.MaxMonitoredItemsPerCall = 0;
            limits.MaxNodesPerHistoryReadData = 0;
            limits.MaxNodesPerHistoryReadEvents = 0;
            limits.MaxNodesPerHistoryUpdateData = 0;
            limits.MaxNodesPerHistoryUpdateEvents = 0;
            limits.MaxNodesPerNodeManagement = 0;
            limits.MaxNodesPerRegisterNodes = 0;
            limits.MaxNodesPerTranslateBrowsePathsToNodeIds = 0;
        }

        // ----------------------------------------------------------------
        // continuation points
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 004")]
        public async Task HistoryReadConsumesAllContinuationPointsAsync()
        {
            uint max = await ReadUInt32CapabilityAsync(
                VariableIds.Server_ServerCapabilities_MaxHistoryContinuationPoints).ConfigureAwait(false);
            Assert.That(max, Is.EqualTo((uint)FixtureMaxHistoryContinuationPoints));

            NodeId nodeId = ToNodeId(Constants.ScalarStaticDouble);
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            var continuationPoints = new List<ByteString>();
            try
            {
                for (int i = 0; i < max; i++)
                {
                    HistoryReadResult result = await ReadRawOneValueAsync(session, nodeId).ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, $"HistoryRead #{i}: {result.StatusCode}");
                    Assert.That(result.ContinuationPoint.IsEmpty, Is.False,
                        $"HistoryRead #{i} must return a continuation point.");
                    continuationPoints.Add(result.ContinuationPoint);
                }

                // Part 4 7.9: a further request frees the oldest continuation point
                // of the session instead of failing.
                HistoryReadResult extra = await ReadRawOneValueAsync(session, nodeId).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(extra.StatusCode), Is.True, $"HistoryRead #{max}: {extra.StatusCode}");
                Assert.That(extra.ContinuationPoint.IsEmpty, Is.False);
                ByteString oldest = continuationPoints[0];
                continuationPoints.RemoveAt(0);
                continuationPoints.Add(extra.ContinuationPoint);

                HistoryReadResponse continued = await session.HistoryReadAsync(
                    null,
                    new ExtensionObject(RawDetails(1)),
                    TimestampsToReturn.Both,
                    false,
                    new HistoryReadValueId[] { new() { NodeId = nodeId, ContinuationPoint = oldest } }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(continued.Results[0].StatusCode.Code, Is.EqualTo(StatusCodes.BadContinuationPointInvalid),
                    "The oldest continuation point must have been freed.");
            }
            finally
            {
                if (continuationPoints.Count > 0)
                {
                    HistoryReadValueId[] release = continuationPoints
                        .Select(cp => new HistoryReadValueId { NodeId = nodeId, ContinuationPoint = cp })
                        .ToArray();
                    await session.HistoryReadAsync(
                        null,
                        new ExtensionObject(RawDetails(1)),
                        TimestampsToReturn.Both,
                        true,
                        release.ToArrayOf(),
                        CancellationToken.None).ConfigureAwait(false);
                }
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        // ----------------------------------------------------------------
        // array, string and byte string lengths
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 005a")]
        public async Task ArraysRespectMaxArrayLengthAsync()
        {
            uint max = await ReadUInt32CapabilityAsync(
                VariableIds.Server_ServerCapabilities_MaxArrayLength).ConfigureAwait(false);
            Assert.That(max, Is.EqualTo((uint)FixtureMaxArrayLength));

            NodeId nodeId = ToNodeId(new ExpandedNodeId("Scalar_Static_Arrays_Byte", Constants.ReferenceServerNamespaceUri));
            DataValue original = await ReadAsync(nodeId).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(original.StatusCode), Is.True);
            try
            {
                StatusCode atLimit = await WriteValueAsync(Session, nodeId, Variant.From(new byte[max].ToArrayOf()))
                    .ConfigureAwait(false);
                Assert.That(atLimit, Is.EqualTo(StatusCodes.Good), "An array of MaxArrayLength must be writable.");
                DataValue readBack = await ReadAsync(nodeId).ConfigureAwait(false);
                Assert.That(readBack.WrappedValue.TryGetValue(out ArrayOf<byte> bytes), Is.True);
                Assert.That(bytes.Count, Is.EqualTo((int)max));

                await AssertRejectedOverLimitAsync(
                    nodeId, Variant.From(new byte[max + 1].ToArrayOf()), (int)max).ConfigureAwait(false);
            }
            finally
            {
                await WriteValueAsync(Session, nodeId, original.WrappedValue).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 005c")]
        public async Task EventFilterRespectsMaxArrayLengthAsync()
        {
            uint max = await ReadUInt32CapabilityAsync(
                VariableIds.Server_ServerCapabilities_MaxArrayLength).ConfigureAwait(false);
            Assert.That(max, Is.EqualTo((uint)FixtureMaxArrayLength));

            uint subscriptionId = await CreateSetupSubscriptionAsync(publishingInterval: 100).ConfigureAwait(false);
            try
            {
                // at the limit: MaxArrayLength select clauses are accepted
                MonitoredItemCreateResult atLimit = await CreateEventItemAsync(
                    Session, subscriptionId, (int)max).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(atLimit.StatusCode), Is.True, $"At limit: {atLimit.StatusCode}");

                // one over: the request is rejected and the server stays operational
                ISession aux = await OpenLargeQuotaSessionAsync().ConfigureAwait(false);
                try
                {
                    uint auxSubscription = (await aux.CreateSubscriptionAsync(
                        null, 100, 100, 10, 0, true, 0, CancellationToken.None).ConfigureAwait(false)).SubscriptionId;
                    StatusCode overStatus;
                    try
                    {
                        MonitoredItemCreateResult over = await CreateEventItemAsync(
                            aux, auxSubscription, (int)max + 1).ConfigureAwait(false);
                        overStatus = over.StatusCode;
                    }
                    catch (ServiceResultException sre)
                    {
                        overStatus = sre.StatusCode;
                    }
                    Assert.That(StatusCode.IsBad(overStatus), Is.True,
                        "An EventFilter with more than MaxArrayLength select clauses must be rejected.");
                }
                finally
                {
                    await CloseAsync(aux).ConfigureAwait(false);
                }
                await AssertServerOperationalAsync().ConfigureAwait(false);
            }
            finally
            {
                await DeleteSubscriptionAsync(Session, subscriptionId).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 006a")]
        public async Task StringsRespectMaxStringLengthAsync()
        {
            uint max = await ReadUInt32CapabilityAsync(
                VariableIds.Server_ServerCapabilities_MaxStringLength).ConfigureAwait(false);
            Assert.That(max, Is.EqualTo((uint)FixtureMaxStringLength));

            NodeId nodeId = ToNodeId(Constants.ScalarStaticString);
            DataValue original = await ReadAsync(nodeId).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(original.StatusCode), Is.True);
            try
            {
                string atLimitValue = new('s', (int)max);
                StatusCode atLimit = await WriteValueAsync(Session, nodeId, Variant.From(atLimitValue))
                    .ConfigureAwait(false);
                Assert.That(atLimit, Is.EqualTo(StatusCodes.Good), "A string of MaxStringLength must be writable.");
                DataValue readBack = await ReadAsync(nodeId).ConfigureAwait(false);
                Assert.That(readBack.WrappedValue.GetString(), Has.Length.EqualTo((int)max));

                await AssertRejectedOverLimitAsync(
                    nodeId, Variant.From(new string('s', (int)max + 1)), (int)max).ConfigureAwait(false);
            }
            finally
            {
                await WriteValueAsync(Session, nodeId, original.WrappedValue).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 006b")]
        public async Task MethodStringArgumentRespectsMaxStringLengthAsync()
        {
            uint max = await ReadUInt32CapabilityAsync(
                VariableIds.Server_ServerCapabilities_MaxStringLength).ConfigureAwait(false);
            NodeId methods = ToNodeId(new ExpandedNodeId("Methods", Constants.ReferenceServerNamespaceUri));
            NodeId input = ToNodeId(Constants.MethodInput);

            CallMethodResult atLimit = await CallAsync(
                Session, methods, input, Variant.From(new string('m', (int)max))).ConfigureAwait(false);
            Assert.That(atLimit.StatusCode, Is.EqualTo(StatusCodes.Good),
                "A String InputArgument of MaxStringLength must be accepted.");

            ISession aux = await OpenLargeQuotaSessionAsync().ConfigureAwait(false);
            try
            {
                StatusCode overStatus;
                try
                {
                    CallMethodResult over = await CallAsync(
                        aux, methods, input, Variant.From(new string('m', (int)max + 1))).ConfigureAwait(false);
                    overStatus = over.StatusCode;
                }
                catch (ServiceResultException sre)
                {
                    overStatus = sre.StatusCode;
                }
                Assert.That(StatusCode.IsBad(overStatus), Is.True,
                    "A String InputArgument longer than MaxStringLength must be rejected.");
            }
            finally
            {
                await CloseAsync(aux).ConfigureAwait(false);
            }
            await AssertServerOperationalAsync().ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 007a")]
        public async Task ByteStringsRespectMaxByteStringLengthAsync()
        {
            uint max = await ReadUInt32CapabilityAsync(
                VariableIds.Server_ServerCapabilities_MaxByteStringLength).ConfigureAwait(false);
            Assert.That(max, Is.EqualTo((uint)FixtureMaxByteStringLength));

            NodeId nodeId = ToNodeId(Constants.ScalarStaticByteString);
            DataValue original = await ReadAsync(nodeId).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(original.StatusCode), Is.True);
            try
            {
                StatusCode atLimit = await WriteValueAsync(
                    Session, nodeId, Variant.From(ByteString.From(new byte[max]))).ConfigureAwait(false);
                Assert.That(atLimit, Is.EqualTo(StatusCodes.Good), "A ByteString of MaxByteStringLength must be writable.");
                DataValue readBack = await ReadAsync(nodeId).ConfigureAwait(false);
                Assert.That(readBack.WrappedValue.GetByteString().Length, Is.EqualTo((int)max));

                await AssertRejectedOverLimitAsync(
                    nodeId, Variant.From(ByteString.From(new byte[max + 1])), (int)max).ConfigureAwait(false);
            }
            finally
            {
                await WriteValueAsync(Session, nodeId, original.WrappedValue).ConfigureAwait(false);
            }
        }

        // ----------------------------------------------------------------
        // operation limits
        // ----------------------------------------------------------------

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 009")]
        public async Task HistoryReadDataWithMaxNodesAsync()
        {
            uint max = await ReadLimitAsync(
                VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryReadData).ConfigureAwait(false);
            NodeId nodeId = ToNodeId(Constants.ScalarStaticDouble);

            HistoryReadResponse response = await HistoryReadAsync(
                new ExtensionObject(FutureRawDetails()), nodeId, (int)max).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo((int)max));
            Assert.That(response.Results.ToArray()!.All(r => StatusCode.IsGood(r.StatusCode)), Is.True,
                "Every HistoryRead operation at the limit must succeed.");
            await ReleaseHistoryContinuationPointsAsync(response, nodeId).ConfigureAwait(false);

            ServiceResultException? sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => HistoryReadAsync(new ExtensionObject(FutureRawDetails()), nodeId, (int)max + 1));
            Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 010")]
        public async Task HistoryReadEventsWithMaxNodesAsync()
        {
            uint max = await ReadLimitAsync(
                VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryReadEvents).ConfigureAwait(false);
            // The reference server has one event history notifier; the request
            // repeats it to fill the request.
            NodeId notifier = ToNodeId(new ExpandedNodeId("CTT", Constants.ReferenceServerNamespaceUri));
            DataValue eventNotifier = await ReadAsync(notifier, Attributes.EventNotifier).ConfigureAwait(false);
            Assert.That(eventNotifier.WrappedValue.GetByte() & EventNotifiers.HistoryRead, Is.Not.Zero);

            HistoryReadResponse response = await HistoryReadAsync(
                new ExtensionObject(EventDetails()), notifier, (int)max).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo((int)max));
            Assert.That(response.Results.ToArray()!.All(r => StatusCode.IsGood(r.StatusCode)), Is.True,
                "Every event HistoryRead operation at the limit must succeed.");
            await ReleaseHistoryContinuationPointsAsync(response, notifier).ConfigureAwait(false);

            ServiceResultException? sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => HistoryReadAsync(new ExtensionObject(EventDetails()), notifier, (int)max + 1));
            Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 012")]
        public async Task HistoryUpdateDataWithMaxNodesAsync()
        {
            uint max = await ReadLimitAsync(
                VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryUpdateData).ConfigureAwait(false);
            NodeId nodeId = ToNodeId(Constants.ScalarStaticDouble);

            // Deleting at a time without history changes nothing, so the request
            // is safe to repeat; it only exercises the operation limit.
            ExtensionObject Details() => new(new DeleteAtTimeDetails
            {
                NodeId = nodeId,
                ReqTimes = new DateTimeUtc[] { new(new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc)) }.ToArrayOf()
            });

            HistoryUpdateResponse response = await HistoryUpdateAsync(Details, (int)max).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            Assert.That(response.Results.Count, Is.EqualTo((int)max));
            Assert.That(response.Results.ToArray()!.All(r => r.StatusCode != StatusCodes.BadTooManyOperations), Is.True);

            ServiceResultException? sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => HistoryUpdateAsync(Details, (int)max + 1));
            Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 013")]
        public async Task HistoryUpdateEventsWithMaxNodesAsync()
        {
            uint max = await ReadLimitAsync(
                VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryUpdateEvents).ConfigureAwait(false);
            NodeId notifier = ToNodeId(new ExpandedNodeId("CTT", Constants.ReferenceServerNamespaceUri));

            // Deleting an EventId that was never stored changes nothing.
            ExtensionObject Details() => new(new DeleteEventDetails
            {
                NodeId = notifier,
                EventIds = new ByteString[] { ByteString.From(Guid.NewGuid().ToByteArray()) }.ToArrayOf()
            });

            HistoryUpdateResponse response = await HistoryUpdateAsync(Details, (int)max).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            Assert.That(response.Results.Count, Is.EqualTo((int)max));
            Assert.That(response.Results.ToArray()!.All(r => r.StatusCode != StatusCodes.BadTooManyOperations), Is.True);

            ServiceResultException? sre = await Assert.ThrowsAsync<ServiceResultException>(
                () => HistoryUpdateAsync(Details, (int)max + 1));
            Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 014")]
        public async Task CallWithMaxMethodsAsync()
        {
            uint max = await ReadLimitAsync(
                VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerMethodCall).ConfigureAwait(false);
            NodeId methods = ToNodeId(new ExpandedNodeId("Methods", Constants.ReferenceServerNamespaceUri));
            NodeId voidMethod = ToNodeId(new ExpandedNodeId("Methods_Void", Constants.ReferenceServerNamespaceUri));

            ArrayOf<CallMethodRequest> Requests(int count) => Enumerable.Range(0, count)
                .Select(_ => new CallMethodRequest { ObjectId = methods, MethodId = voidMethod })
                .ToArray().ToArrayOf();

            CallResponse response = await Session.CallAsync(null, Requests((int)max), CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo((int)max));
            Assert.That(response.Results.ToArray()!.All(r => r.StatusCode == StatusCodes.Good), Is.True);

            ServiceResultException? sre = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await Session.CallAsync(null, Requests((int)max + 1), CancellationToken.None)
                    .ConfigureAwait(false));
            Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 018")]
        public async Task AddNodesWithMaxNodesAsync()
        {
            uint max = await ReadLimitAsync(
                VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerNodeManagement).ConfigureAwait(false);
            string prefix = "CttMaxAddNodes_" + Guid.NewGuid().ToString("N") + "_";

            ArrayOf<AddNodesItem> Items(int count) => Enumerable.Range(0, count)
                .Select(i => new AddNodesItem
                {
                    ParentNodeId = new ExpandedNodeId(ObjectIds.ObjectsFolder),
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    BrowseName = new QualifiedName(prefix + i, 2),
                    NodeClass = NodeClass.Object,
                    NodeAttributes = new ExtensionObject(new ObjectAttributes
                    {
                        DisplayName = new LocalizedText(prefix + i)
                    }),
                    TypeDefinition = new ExpandedNodeId(ObjectTypeIds.BaseObjectType)
                })
                .ToArray().ToArrayOf();

            AddNodesResponse response = await Session.AddNodesAsync(null, Items((int)max), CancellationToken.None)
                .ConfigureAwait(false);
            var added = response.Results.ToArray()!
                .Where(r => StatusCode.IsGood(r.StatusCode))
                .Select(r => r.AddedNodeId)
                .ToList();
            try
            {
                Assert.That(response.Results.Count, Is.EqualTo((int)max));
                Assert.That(added, Has.Count.EqualTo((int)max), "Every AddNodes operation at the limit must succeed.");

                ServiceResultException? sre = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await Session.AddNodesAsync(null, Items((int)max + 1), CancellationToken.None)
                        .ConfigureAwait(false));
                Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            }
            finally
            {
                if (added.Count > 0)
                {
                    DeleteNodesResponse deleted = await Session.DeleteNodesAsync(
                        null,
                        added.Select(id => new DeleteNodesItem { NodeId = id, DeleteTargetReferences = true })
                            .ToArray().ToArrayOf(),
                        CancellationToken.None).ConfigureAwait(false);
                    Assert.That(deleted.Results.ToArray()!.All(StatusCode.IsGood), Is.True);
                }
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 019")]
        public async Task CreateMonitoredItemsWithMaxItemsAsync()
        {
            uint max = await ReadLimitAsync(
                VariableIds.Server_ServerCapabilities_OperationLimits_MaxMonitoredItemsPerCall).ConfigureAwait(false);
            uint subscriptionId = await CreateSetupSubscriptionAsync(publishingInterval: 100).ConfigureAwait(false);
            try
            {
                CreateMonitoredItemsResponse response = await CreateDataItemsAsync(subscriptionId, (int)max, 0)
                    .ConfigureAwait(false);
                Assert.That(response.Results.Count, Is.EqualTo((int)max));
                Assert.That(response.Results.ToArray()!.All(r => r.StatusCode == StatusCodes.Good), Is.True);

                ServiceResultException? sre = await Assert.ThrowsAsync<ServiceResultException>(
                    () => CreateDataItemsAsync(subscriptionId, (int)max + 1, (uint)max));
                Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            }
            finally
            {
                await DeleteSubscriptionAsync(Session, subscriptionId).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 074")]
        public async Task SetTriggeringWithHalfAddAndHalfRemoveAsync()
        {
            (uint subscriptionId, uint trigger, uint[] items, uint half) = await PrepareTriggeringAsync(1)
                .ConfigureAwait(false);
            try
            {
                // Link x/2 items first so that the measured call removes existing links.
                SetTriggeringResponse setup = await Session.SetTriggeringAsync(
                    null,
                    subscriptionId,
                    trigger,
                    items.Take((int)half).ToArray().ToArrayOf(),
                    default,
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(setup.AddResults.ToArray()!.All(r => r == StatusCodes.Good), Is.True);

                SetTriggeringResponse response = await Session.SetTriggeringAsync(
                    null,
                    subscriptionId,
                    trigger,
                    items.Take((int)half).ToArray().ToArrayOf(),
                    items.Take((int)half).ToArray().ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
                Assert.That(response.AddResults.Count, Is.EqualTo((int)half));
                Assert.That(response.AddResults.ToArray()!.All(r => r == StatusCodes.Good), Is.True);
                Assert.That(response.RemoveResults.Count, Is.EqualTo((int)half));
                Assert.That(response.RemoveResults.ToArray()!.All(r => r == StatusCodes.Good), Is.True,
                    "Every link created before must be removed successfully.");
            }
            finally
            {
                await DeleteSubscriptionAsync(Session, subscriptionId).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 075")]
        public async Task SetTriggeringWithOneTooManyLinksToAddAsync()
        {
            (uint subscriptionId, uint trigger, uint[] items, uint half) = await PrepareTriggeringAsync(1)
                .ConfigureAwait(false);
            try
            {
                ServiceResultException? sre = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await Session.SetTriggeringAsync(
                        null,
                        subscriptionId,
                        trigger,
                        items.Take((int)half + 1).ToArray().ToArrayOf(),
                        items.Take((int)half).ToArray().ToArrayOf(),
                        CancellationToken.None).ConfigureAwait(false));
                Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            }
            finally
            {
                await DeleteSubscriptionAsync(Session, subscriptionId).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info Server Capabilities | 076")]
        public async Task SetTriggeringWithOneTooManyLinksToRemoveAsync()
        {
            (uint subscriptionId, uint trigger, uint[] items, uint half) = await PrepareTriggeringAsync(1)
                .ConfigureAwait(false);
            try
            {
                ServiceResultException? sre = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await Session.SetTriggeringAsync(
                        null,
                        subscriptionId,
                        trigger,
                        items.Take((int)half).ToArray().ToArrayOf(),
                        items.Take((int)half + 1).ToArray().ToArrayOf(),
                        CancellationToken.None).ConfigureAwait(false));
                Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            }
            finally
            {
                await DeleteSubscriptionAsync(Session, subscriptionId).ConfigureAwait(false);
            }
        }

        // ----------------------------------------------------------------
        // helpers
        // ----------------------------------------------------------------

        private async Task<uint> ReadLimitAsync(NodeId limitId)
        {
            uint max = await ReadUInt32CapabilityAsync(limitId).ConfigureAwait(false);
            Assert.That(max, Is.GreaterThan(0u), "The fixture configures a finite operation limit.");
            return max;
        }

        private static ReadRawModifiedDetails RawDetails(uint numValues)
        {
            return new ReadRawModifiedDetails
            {
                StartTime = DateTime.UtcNow.AddDays(-30),
                EndTime = DateTime.UtcNow.AddMinutes(1),
                NumValuesPerNode = numValues,
                IsReadModified = false,
                ReturnBounds = false
            };
        }

        private static ReadRawModifiedDetails FutureRawDetails()
        {
            // a time range without history: no values, so no continuation points
            return new ReadRawModifiedDetails
            {
                StartTime = DateTime.UtcNow.AddDays(1),
                EndTime = DateTime.UtcNow.AddDays(2),
                NumValuesPerNode = 1,
                IsReadModified = false,
                ReturnBounds = false
            };
        }

        private static ReadEventDetails EventDetails()
        {
            var filter = new EventFilter();
            filter.AddSelectClause(ObjectTypeIds.BaseEventType, new QualifiedName(BrowseNames.EventId));
            return new ReadEventDetails
            {
                StartTime = DateTime.UtcNow.AddDays(-30),
                EndTime = DateTime.UtcNow.AddMinutes(1),
                NumValuesPerNode = 1,
                Filter = filter
            };
        }

        private static async Task<HistoryReadResult> ReadRawOneValueAsync(ISession session, NodeId nodeId)
        {
            HistoryReadResponse response = await session.HistoryReadAsync(
                null,
                new ExtensionObject(RawDetails(1)),
                TimestampsToReturn.Both,
                false,
                new HistoryReadValueId[] { new() { NodeId = nodeId } }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }

        private async Task<HistoryReadResponse> HistoryReadAsync(ExtensionObject details, NodeId nodeId, int count)
        {
            return await Session.HistoryReadAsync(
                null,
                details,
                TimestampsToReturn.Both,
                false,
                Enumerable.Range(0, count).Select(_ => new HistoryReadValueId { NodeId = nodeId }).ToArray().ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
        }

        private async Task ReleaseHistoryContinuationPointsAsync(HistoryReadResponse response, NodeId nodeId)
        {
            HistoryReadValueId[] release = response.Results.ToArray()!
                .Where(r => !r.ContinuationPoint.IsEmpty)
                .Select(r => new HistoryReadValueId { NodeId = nodeId, ContinuationPoint = r.ContinuationPoint })
                .ToArray();
            for (int offset = 0; offset < release.Length; offset += 100)
            {
                await Session.HistoryReadAsync(
                    null,
                    new ExtensionObject(RawDetails(1)),
                    TimestampsToReturn.Both,
                    true,
                    release.Skip(offset).Take(100).ToArray().ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }

        private async Task<HistoryUpdateResponse> HistoryUpdateAsync(Func<ExtensionObject> details, int count)
        {
            return await Session.HistoryUpdateAsync(
                null,
                Enumerable.Range(0, count).Select(_ => details()).ToArray().ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
        }

        private async Task<CreateMonitoredItemsResponse> CreateDataItemsAsync(
            uint subscriptionId, int count, uint firstHandle)
        {
            NodeId nodeId = ToNodeId(Constants.ScalarStaticInt32);
            MonitoredItemCreateRequest[] items = Enumerable.Range(0, count)
                .Select(i => new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = firstHandle + (uint)i,
                        SamplingInterval = 1000,
                        QueueSize = 1,
                        DiscardOldest = true
                    }
                })
                .ToArray();
            return await Session.CreateMonitoredItemsAsync(
                null,
                subscriptionId,
                TimestampsToReturn.Both,
                items.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Creates a subscription with one triggering item and x/2 + extra items
        /// that can be linked, where x is MaxMonitoredItemsPerCall.
        /// </summary>
        private async Task<(uint SubscriptionId, uint Trigger, uint[] Items, uint Half)> PrepareTriggeringAsync(
            int extra)
        {
            uint max = await ReadLimitAsync(
                VariableIds.Server_ServerCapabilities_OperationLimits_MaxMonitoredItemsPerCall).ConfigureAwait(false);
            uint half = max / 2;
            uint subscriptionId = await CreateSetupSubscriptionAsync(publishingInterval: 100).ConfigureAwait(false);
            CreateMonitoredItemsResponse response = await CreateDataItemsAsync(
                subscriptionId, (int)half + extra + 1, 0).ConfigureAwait(false);
            Assert.That(response.Results.ToArray()!.All(r => r.StatusCode == StatusCodes.Good), Is.True);
            uint[] ids = response.Results.ToArray()!.Select(r => r.MonitoredItemId).ToArray();
            return (subscriptionId, ids[0], ids.Skip(1).ToArray(), half);
        }

        private static async Task<MonitoredItemCreateResult> CreateEventItemAsync(
            ISession session, uint subscriptionId, int selectClauses)
        {
            var filter = new EventFilter();
            for (int i = 0; i < selectClauses; i++)
            {
                filter.AddSelectClause(ObjectTypeIds.BaseEventType, new QualifiedName(BrowseNames.Message));
            }
            CreateMonitoredItemsResponse response = await session.CreateMonitoredItemsAsync(
                null,
                subscriptionId,
                TimestampsToReturn.Both,
                new MonitoredItemCreateRequest[]
                {
                    new()
                    {
                        ItemToMonitor = new ReadValueId { NodeId = ObjectIds.Server, AttributeId = Attributes.EventNotifier },
                        MonitoringMode = MonitoringMode.Sampling,
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = 1,
                            QueueSize = 10,
                            DiscardOldest = true,
                            Filter = new ExtensionObject(filter)
                        }
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }

        private static async Task DeleteSubscriptionAsync(ISession session, uint subscriptionId)
        {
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

        private static async Task<StatusCode> WriteValueAsync(ISession session, NodeId nodeId, Variant value)
        {
            WriteResponse response = await session.WriteAsync(
                null,
                new WriteValue[]
                {
                    new() { NodeId = nodeId, AttributeId = Attributes.Value, Value = new DataValue(value) }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }

        /// <summary>
        /// Writes a value one over the limit through a session whose client side
        /// encoding limits are larger than the server's, then checks that the
        /// server rejected it, kept the old value and is still operational.
        /// </summary>
        private async Task AssertRejectedOverLimitAsync(NodeId nodeId, Variant overLimit, int limit)
        {
            ISession aux = await OpenLargeQuotaSessionAsync().ConfigureAwait(false);
            StatusCode status;
            try
            {
                status = await WriteValueAsync(aux, nodeId, overLimit).ConfigureAwait(false);
            }
            catch (ServiceResultException sre)
            {
                status = sre.StatusCode;
            }
            finally
            {
                await CloseAsync(aux).ConfigureAwait(false);
            }
            Assert.That(StatusCode.IsBad(status), Is.True, $"A value over the limit must be rejected (got {status}).");

            await AssertServerOperationalAsync().ConfigureAwait(false);
            DataValue current = await ReadAsync(nodeId).ConfigureAwait(false);
            int length = current.WrappedValue.TryGetValue(out ArrayOf<byte> array) ? array.Count
                : current.WrappedValue.TryGetValue(out string? text) ? text!.Length
                : current.WrappedValue.GetByteString().Length;
            Assert.That(length, Is.EqualTo(limit), "The rejected write must not change the value.");
        }

        private async Task AssertServerOperationalAsync()
        {
            DataValue state = await ReadAsync(VariableIds.Server_ServerStatus_State).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(state.StatusCode), Is.True, "The server must stay operational.");
        }

        private async Task<ISession> OpenLargeQuotaSessionAsync()
        {
            ConfiguredEndpoint endpoint = await ClientFixture.GetEndpointAsync(ServerUrl, SecurityPolicies.None)
                .ConfigureAwait(false);
            endpoint.Configuration!.MaxArrayLength = 16 * FixtureMaxArrayLength;
            endpoint.Configuration.MaxStringLength = 16 * FixtureMaxStringLength;
            endpoint.Configuration.MaxByteStringLength = 16 * FixtureMaxByteStringLength;
            return await ClientFixture.ConnectAsync(endpoint).ConfigureAwait(false);
        }
    }
}
