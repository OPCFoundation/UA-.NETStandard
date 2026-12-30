// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2007: tests run without a SynchronizationContext.
#pragma warning disable CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Historian.InMemory;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Historian
{
    /// <summary>
    /// Verifies the response byte budget of modified and processed HistoryReads: a page holds
    /// at most the values, with their modification infos, that fit the rest of the budget, and
    /// the client continues with a continuation point instead of the whole read failing.
    /// </summary>
    [TestFixture]
    [Category("Historian")]
    [Parallelizable(ParallelScope.All)]
    public sealed class HistorianPagedReadResponseBudgetTests
    {
        private const int kMaxMessageSize = 16 * 1024;

        /// <summary>
        /// A modified read of many nodes whose values exceed the message size limit returns
        /// responses that encode within the limit, and the continuation points return every
        /// modification of every node once, in order and with its own info. The infos are
        /// larger than the values, so pages sized by the values alone would not fit.
        /// </summary>
        [TestCase(1, 0u, RequestEncoding.Binary)]
        [TestCase(1, uint.MaxValue, RequestEncoding.Binary)]
        [TestCase(40, 0u, RequestEncoding.Binary)]
        [TestCase(40, 70u, RequestEncoding.Binary)]
        [TestCase(1, 0u, RequestEncoding.Json)]
        [TestCase(1, uint.MaxValue, RequestEncoding.Json)]
        [TestCase(10, 70u, RequestEncoding.Json)]
        public async Task ModifiedReadPagesEveryModificationWithinTheMessageSizeLimitAsync(
            int nodeCount, uint numValuesPerNode, RequestEncoding encoding)
        {
            const int valueCount = 300;
            var h = new Harness(userName: new string((char)0x00FC, 50), encoding);
            NodeId[] nodeIds = [.. Enumerable.Range(0, nodeCount).Select(_ => h.Seed(valueCount, ii => new Variant(ii)))];
            ReadRawModifiedDetails details = CreateModifiedDetails(numValuesPerNode);

            List<int>[] seen = await ReadAllAsync(
                h,
                nodeIds,
                returnsModifiedValues: true,
                (nodeToRead, result) => ReadModifiedAsync(h, nodeToRead, details, result));

            foreach (List<int> values in seen)
            {
                Assert.That(values, Is.EqualTo(Enumerable.Range(0, valueCount)));
            }
        }

        /// <summary>
        /// A modified read without a response byte budget (an in-process caller) returns the
        /// whole page the provider reads.
        /// </summary>
        [Test]
        public async Task ModifiedReadWithoutAResponseBudgetReturnsTheWholePageAsync()
        {
            var h = new Harness(userName: "user");
            NodeId nodeId = h.Seed(300, ii => new Variant(ii));
            var result = new HistoryReadResult();

            ServiceResult error = await ReadModifiedAsync(
                h, new HistoryReadValueId { NodeId = nodeId }, CreateModifiedDetails(uint.MaxValue), result);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(GetIndexes(result), Has.Count.EqualTo(300));
            Assert.That(result.ContinuationPoint.IsEmpty, Is.True);
        }

        /// <summary>
        /// A modified read whose first value does not fit what other operations of the
        /// request left of the budget returns no values and a continuation point that resumes
        /// at that value.
        /// </summary>
        [Test]
        public async Task ModifiedReadAfterOtherResultsSpentTheBudgetResumesAtItsFirstValueAsync()
        {
            var h = new Harness(userName: "user");
            NodeId nodeId = h.Seed(10, ii => new Variant(ii));
            ReadRawModifiedDetails details = CreateModifiedDetails(0);
            h.Execution.StartResponseBudget(kMaxMessageSize);
            // a value is 1 + 5 + 8 bytes and its info 8 + 4 + 8: the value alone fits.
            Assert.That(h.Execution.TryChargeResponse(kMaxMessageSize - 20), Is.True);
            var first = new HistoryReadResult();

            ServiceResult error = await ReadModifiedAsync(
                h, new HistoryReadValueId { NodeId = nodeId }, details, first);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(first.ContinuationPoint.IsEmpty, Is.False);
            Assert.That(GetIndexes(first), Is.Empty);
            Assert.That(h.Execution.ResponseBytesRemaining, Is.EqualTo(20));

            h.Execution.StartResponseBudget(kMaxMessageSize);
            var next = new HistoryReadResult();
            error = await ReadModifiedAsync(
                h,
                new HistoryReadValueId { NodeId = nodeId, ContinuationPoint = first.ContinuationPoint },
                details,
                next);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(GetIndexes(next), Is.EqualTo(Enumerable.Range(0, 10)));
            Assert.That(next.ContinuationPoint.IsEmpty, Is.True);
        }

        /// <summary>
        /// A modified value that fits the response size limit only without its modification
        /// info fails the read with BadResponseTooLarge.
        /// </summary>
        [Test]
        public async Task ModifiedReadOfAnInfoLargerThanTheResponseSizeLimitFailsAsync()
        {
            var h = new Harness(userName: new string('u', 5000));
            NodeId nodeId = h.Seed(3, ii => new Variant(ii));
            h.Execution.StartResponseBudget(4096);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ReadModifiedAsync(
                    h,
                    new HistoryReadValueId { NodeId = nodeId },
                    CreateModifiedDetails(0),
                    new HistoryReadResult())))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
            Assert.That(h.Execution.ResponseBudgetExceeded, Is.True);
        }

        /// <summary>
        /// A provider that does not know the page limit and takes MaxValues as the quota of
        /// the whole read gets the client's MaxValues, never one lowered to the budget: a
        /// page that does not fit is refused instead of being returned as a complete read
        /// with values missing.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ModifiedReadOfAProviderWithoutPageLimitIsNeverTruncatedAsync(bool isBudgetUsed)
        {
            var h = new Harness(userName: "user");
            var nodeId = new NodeId("legacy", 1);
            var requests = new List<HistorianModifiedReadRequest>();
            IHistorianProvider provider = CreateQuotaProvider(requests);
            h.Execution.StartResponseBudget(1000);
            if (isBudgetUsed)
            {
                Assert.That(h.Execution.TryChargeResponse(500), Is.True);
            }
            var result = new HistoryReadResult();
            ValueTask<ServiceResult> ReadAsync()
            {
                return HistorianDispatcher.DispatchRawReadAsync(
                    h.SystemContext,
                    provider,
                    CreateVariable(nodeId),
                    new HistoryReadValueId { NodeId = nodeId },
                    CreateModifiedDetails(100),
                    TimestampsToReturn.Source,
                    result,
                    CancellationToken.None);
            }

            if (isBudgetUsed)
            {
                Assert.That(ServiceResult.IsGood(await ReadAsync()), Is.True);
                Assert.That(GetIndexes(result), Is.Empty);
                Assert.That(result.ContinuationPoint.IsEmpty, Is.False);
            }
            else
            {
                ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await ReadAsync()))!;
                Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
            }
            Assert.That(requests, Is.Not.Empty);
            Assert.That(requests.Select(request => request.MaxValues), Is.All.EqualTo(100u));
            Assert.That(requests.Select(request => request.PageLimit), Is.All.InRange(1u, 1000u / 25u));
        }

        /// <summary>
        /// A processed read of many nodes whose values exceed the message size limit returns
        /// responses that encode within the limit, and the continuation points return every
        /// interval once and in order, whether the provider computes the aggregate or the
        /// server buffers the values it calculated.
        /// </summary>
        [TestCase(1, true, RequestEncoding.Binary)]
        [TestCase(1, false, RequestEncoding.Binary)]
        [TestCase(20, true, RequestEncoding.Binary)]
        [TestCase(20, false, RequestEncoding.Binary)]
        [TestCase(1, true, RequestEncoding.Json)]
        [TestCase(1, false, RequestEncoding.Json)]
        [TestCase(10, true, RequestEncoding.Json)]
        public async Task ProcessedReadPagesEveryIntervalWithinTheMessageSizeLimitAsync(
            int nodeCount, bool isNative, RequestEncoding encoding)
        {
            const int valueCount = 1200;
            var h = new Harness(userName: "user", encoding);
            IHistorianProvider provider = isNative ? CreateProcessedProvider(valueCount) : h.Provider;
            NodeId[] nodeIds = [.. Enumerable.Range(0, nodeCount).Select(_ => h.Seed(valueCount, ii => new Variant((double)ii)))];
            var details = new ReadProcessedDetails
            {
                StartTime = Harness.BaseTime,
                EndTime = Harness.BaseTime.AddSeconds(valueCount),
                ProcessingInterval = 1000,
                AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
            };
            await h.AggregateManager.RegisterFactoryAsync(
                ObjectIds.AggregateFunction_Start,
                BrowseNames.AggregateFunction_Start,
                Aggregators.CreateStandardCalculator);

            List<int>[] seen = await ReadAllAsync(
                h,
                nodeIds,
                returnsModifiedValues: false,
                (nodeToRead, result) => HistorianDispatcher.DispatchProcessedReadAsync(
                    h.SystemContext,
                    provider,
                    CreateVariable(nodeToRead.NodeId),
                    nodeToRead,
                    details,
                    ObjectIds.AggregateFunction_Start,
                    TimestampsToReturn.Source,
                    result,
                    CancellationToken.None));

            foreach (List<int> values in seen)
            {
                Assert.That(values, Is.EqualTo(Enumerable.Range(0, valueCount)));
            }
        }

        /// <summary>
        /// A raw read of a JSON encoded request returns pages that encode within the limit
        /// and every value once and in order, also of values that JSON encodes in fewer
        /// bytes than the binary encoding.
        /// </summary>
        [TestCase(0u)]
        [TestCase(uint.MaxValue)]
        public async Task JsonRawReadPagesEveryValueWithinTheMessageSizeLimitAsync(uint numValuesPerNode)
        {
            const int valueCount = 1000;
            var h = new Harness(userName: "user", RequestEncoding.Json);
            NodeId[] nodeIds = [.. Enumerable.Range(0, 3).Select(_ => h.Seed(valueCount, ii => new Variant((double)ii)))];
            ReadRawModifiedDetails details = CreateModifiedDetails(numValuesPerNode);
            details.IsReadModified = false;

            List<int>[] seen = await ReadAllAsync(
                h,
                nodeIds,
                returnsModifiedValues: false,
                (nodeToRead, result) => ReadModifiedAsync(h, nodeToRead, details, result));

            foreach (List<int> values in seen)
            {
                Assert.That(values, Is.EqualTo(Enumerable.Range(0, valueCount)));
            }
        }

        /// <summary>
        /// A value that alone exceeds the message size limit of a JSON encoded request fails
        /// the read with BadResponseTooLarge.
        /// </summary>
        [Test]
        public async Task JsonRawReadOfAValueLargerThanTheResponseSizeLimitFailsAsync()
        {
            var h = new Harness(userName: "user", RequestEncoding.Json);
            // 3200 bytes fit 4096 bytes in the binary encoding, but not as base64.
            NodeId nodeId = h.Seed(3, _ => new Variant(ByteString.From(new byte[3200])));
            ReadRawModifiedDetails details = CreateModifiedDetails(0);
            details.IsReadModified = false;
            h.Execution.StartResponseBudget(4096);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ReadModifiedAsync(
                    h, new HistoryReadValueId { NodeId = nodeId }, details, new HistoryReadResult())))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
        }

        /// <summary>
        /// The CompactEncoding writes the switch field of a union, which the VerboseEncoding
        /// leaves out: a page of unions fits both encodings.
        /// </summary>
        [Test]
        public async Task JsonRawReadPageOfUnionsFitsBothEncodingsAsync()
        {
            var h = new Harness(userName: "user", RequestEncoding.Json);
            ExtensionObject[] unions = [.. Enumerable.Range(0, 20)
                .Select(_ => new ExtensionObject(new TestStructure(new Counter(), 0)))];
            NodeId nodeId = h.Seed(100, _ => new Variant(unions));
            ReadRawModifiedDetails details = CreateModifiedDetails(0);
            details.IsReadModified = false;
            h.Execution.StartResponseBudget(ResponseSizeEstimator.GetHistoryReadResponseBudget(
                kMaxMessageSize, 1, encoding: RequestEncoding.Json));

            var result = new HistoryReadResult();
            ServiceResult error = await ReadModifiedAsync(
                h, new HistoryReadValueId { NodeId = nodeId }, details, result);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.ContinuationPoint.IsEmpty, Is.False);
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? data), Is.True);
            Assert.That(data!.DataValues.Count, Is.GreaterThan(1));
            AssertEncodesWithinTheLimit([result], RequestEncoding.Json);
        }

        /// <summary>
        /// A long NodeId, which no string length limit applies to, fails the read, as the
        /// value itself and inside a structure.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task JsonRawReadOfALongNodeIdFailsAsync(bool inStructure)
        {
            var h = new Harness(userName: "user", RequestEncoding.Json);
            var longNodeId = new NodeId(new string('n', 1_000_000), 0);
            NodeId nodeId = h.Seed(1, _ => inStructure
                ? new Variant(new ExtensionObject(new Argument { Name = "a", DataType = longNodeId }))
                : new Variant(longNodeId));
            ReadRawModifiedDetails details = CreateModifiedDetails(0);
            details.IsReadModified = false;
            h.Execution.StartResponseBudget(4096);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ReadModifiedAsync(
                    h, new HistoryReadValueId { NodeId = nodeId }, details, new HistoryReadResult())))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
        }

        /// <summary>
        /// Measuring a value of many small fields stops at the budget instead of encoding all
        /// of the value.
        /// </summary>
        [Test]
        public async Task JsonMeasurementStopsAtTheBudgetAsync()
        {
            var h = new Harness(userName: "user", RequestEncoding.Json);
            var written = new Counter();
            NodeId nodeId = h.Seed(1, _ => new Variant(new ExtensionObject(new TestStructure(written, 100_000))));
            ReadRawModifiedDetails details = CreateModifiedDetails(0);
            details.IsReadModified = false;
            h.Execution.StartResponseBudget(4096);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ReadModifiedAsync(
                    h, new HistoryReadValueId { NodeId = nodeId }, details, new HistoryReadResult())))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
            // a field takes more than 10 bytes and the writer hands over its bytes in chunks.
            Assert.That(written.Value, Is.InRange(1, 5000));
        }

        /// <summary>
        /// The budget of a modified HistoryRead also reserves the length of the modification
        /// infos array of each result.
        /// </summary>
        [Test]
        public void ModifiedHistoryReadBudgetReservesTheInfosArrayLength()
        {
            Assert.That(
                ResponseSizeEstimator.GetHistoryReadResponseBudget(65536, 3, returnsModifiedValues: true),
                Is.EqualTo(ResponseSizeEstimator.GetHistoryReadResponseBudget(65536, 3) - (3 * 4)));
        }

        /// <summary>
        /// Reads the nodes in requests with a budget of their own until no node has a
        /// continuation point, and checks that every response encodes within the limit.
        /// </summary>
        private static async Task<List<int>[]> ReadAllAsync(
            Harness h,
            NodeId[] nodeIds,
            bool returnsModifiedValues,
            Func<HistoryReadValueId, HistoryReadResult, ValueTask<ServiceResult>> readAsync)
        {
            List<int>[] seen = [.. nodeIds.Select(_ => new List<int>())];
            var pending = nodeIds
                .Select((nodeId, ii) => (Node: ii, ContinuationPoint: ByteString.Empty))
                .ToList();
            int requests = 0;
            while (pending.Count > 0)
            {
                Assert.That(++requests, Is.LessThan(1000), "the read makes no progress");
                h.Execution.StartResponseBudget(ResponseSizeEstimator.GetHistoryReadResponseBudget(
                    kMaxMessageSize,
                    pending.Count,
                    returnsModifiedValues: returnsModifiedValues,
                    encoding: h.Encoding));
                var results = new List<HistoryReadResult>();
                var next = new List<(int Node, ByteString ContinuationPoint)>();
                int count = 0;
                foreach ((int node, ByteString continuationPoint) in pending)
                {
                    var result = new HistoryReadResult();
                    ServiceResult error = await readAsync(
                        new HistoryReadValueId { NodeId = nodeIds[node], ContinuationPoint = continuationPoint },
                        result);
                    Assert.That(ServiceResult.IsGood(error), Is.True);
                    Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                    List<int> indexes = GetIndexes(result);
                    seen[node].AddRange(indexes);
                    count += indexes.Count;
                    results.Add(result);
                    if (!result.ContinuationPoint.IsEmpty)
                    {
                        next.Add((node, result.ContinuationPoint));
                    }
                }
                Assert.That(count, Is.GreaterThan(0), "each response carries values");
                AssertEncodesWithinTheLimit(results, h.Encoding);
                pending = next;
            }
            Assert.That(requests, Is.GreaterThan(1), "the values exceed one response");
            return seen;
        }

        private static void AssertEncodesWithinTheLimit(List<HistoryReadResult> results, RequestEncoding encoding)
        {
            var response = new HistoryReadResponse
            {
                ResponseHeader = new ResponseHeader
                {
                    Timestamp = DateTime.UtcNow,
                    RequestHandle = 1,
                    ServiceResult = StatusCodes.Good
                },
                Results = results.ToArray(),
                DiagnosticInfos = []
            };
            var messageContext = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            messageContext.MaxMessageSize = kMaxMessageSize;
            if (encoding == RequestEncoding.Json)
            {
                using var compact = new JsonEncoder(messageContext, JsonEncoderOptions.Compact);
                Assert.DoesNotThrow(() => compact.EncodeMessage(response));
                using var verbose = new JsonEncoder(messageContext, JsonEncoderOptions.Verbose);
                Assert.DoesNotThrow(() => verbose.EncodeMessage(response));
                return;
            }
            using var encoder = new BinaryEncoder(messageContext);
            Assert.DoesNotThrow(() => encoder.EncodeMessage(response));
        }

        private static ValueTask<ServiceResult> ReadModifiedAsync(
            Harness h,
            HistoryReadValueId nodeToRead,
            ReadRawModifiedDetails details,
            HistoryReadResult result)
        {
            return HistorianDispatcher.DispatchRawReadAsync(
                h.SystemContext,
                h.Provider,
                CreateVariable(nodeToRead.NodeId),
                nodeToRead,
                details,
                TimestampsToReturn.Source,
                result,
                CancellationToken.None);
        }

        private static ReadRawModifiedDetails CreateModifiedDetails(uint numValuesPerNode)
        {
            return new ReadRawModifiedDetails
            {
                StartTime = Harness.BaseTime,
                EndTime = Harness.BaseTime.AddDays(1),
                NumValuesPerNode = numValuesPerNode,
                IsReadModified = true
            };
        }

        /// <summary>
        /// Gets the index each value was seeded with; a modification info has to belong to
        /// its value, which its ModificationTime tells.
        /// </summary>
        private static List<int> GetIndexes(HistoryReadResult result)
        {
            if (!result.HistoryData.TryGetValue(out HistoryModifiedData? modified))
            {
                Assert.That(result.HistoryData.TryGetValue(out HistoryData? data), Is.True);
                return [.. data!.DataValues.ToArray()!.Select(GetIndex)];
            }
            List<int> indexes = [.. modified!.DataValues.ToArray()!.Select(GetIndex)];
            Assert.That(
                modified.ModificationInfos.ToArray()!.Select(info => (DateTime)info.ModificationTime),
                Is.EqualTo(indexes.Select(Harness.GetModificationTime)));
            return indexes;
        }

        private static int GetIndex(DataValue value)
        {
            int index = (int)((DateTime)value.SourceTimestamp - Harness.BaseTime).TotalSeconds;
            Assert.That(
                Convert.ToInt32(value.WrappedValue.AsBoxedObject(), System.Globalization.CultureInfo.InvariantCulture),
                Is.EqualTo(index));
            return index;
        }

        private static BaseDataVariableState CreateVariable(NodeId nodeId)
        {
            return new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("BudgetVar"),
                AccessLevel = AccessLevels.HistoryRead,
                Historizing = true
            };
        }

        /// <summary>
        /// Creates a provider that returns MaxValues modifications without a resume token,
        /// whatever the page limit is.
        /// </summary>
        private static IHistorianProvider CreateQuotaProvider(List<HistorianModifiedReadRequest> requests)
        {
            var provider = new Mock<IHistorianProvider>();
            provider
                .Setup(p => p.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            provider
                .Setup(p => p.GetCapabilitiesAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(HistorianNodeCapabilities.ReadOnly));
            provider.As<IHistorianModifiedProvider>()
                .Setup(p => p.ReadModifiedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianModifiedReadRequest>(),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()))
                .Returns((
                    HistorianOperationContext _,
                    HistorianModifiedReadRequest request,
                    HistorianResumeToken _,
                    CancellationToken _) =>
                {
                    requests.Add(request);
                    ModifiedDataValue[] values = [.. Enumerable.Range(0, (int)request.MaxValues)
                        .Select(ii => new ModifiedDataValue(
                            new DataValue(
                                new Variant(ii),
                                StatusCodes.Good,
                                sourceTimestamp: Harness.BaseTime.AddSeconds(ii)),
                            new ModificationInfo { ModificationTime = Harness.GetModificationTime(ii) }))];
                    return new ValueTask<HistorianPage<ModifiedDataValue>>(
                        new HistorianPage<ModifiedDataValue>(values));
                });
            return provider.Object;
        }

        /// <summary>
        /// Creates a provider that computes aggregates itself and pages them by offset.
        /// </summary>
        private static IHistorianProvider CreateProcessedProvider(int valueCount)
        {
            var provider = new Mock<IHistorianProvider>();
            provider
                .Setup(p => p.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            provider
                .Setup(p => p.GetCapabilitiesAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(HistorianNodeCapabilities.ReadOnly));
            provider.As<IHistorianProcessedProvider>()
                .Setup(p => p.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianProcessedReadRequest>(),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()))
                .Returns((
                    HistorianOperationContext _,
                    HistorianProcessedReadRequest request,
                    HistorianResumeToken token,
                    CancellationToken _) =>
                {
                    int offset = token.IsEmpty ? 0 : BitConverter.ToInt32(token.State.ToArray(), 0);
                    Assert.That(request.PageLimit, Is.InRange(1u, kMaxMessageSize / 9u), "capped by the budget");
                    int count = (int)Math.Min(request.PageLimit, valueCount - offset);
                    DataValue[] values = [.. Enumerable.Range(offset, count).Select(ii => new DataValue(
                        new Variant((double)ii),
                        StatusCodes.Good,
                        sourceTimestamp: Harness.BaseTime.AddSeconds(ii)))];
                    return new ValueTask<HistorianPage<DataValue>>(new HistorianPage<DataValue>(
                        values,
                        offset + count < valueCount
                            ? new HistorianResumeToken(ByteString.From(BitConverter.GetBytes(offset + count)))
                            : default));
                });
            return provider.Object;
        }

        private sealed class Counter
        {
            public int Value;
        }

        /// <summary>
        /// A structure that writes a switch field and a number of small fields.
        /// </summary>
        private sealed class TestStructure(Counter written, int fieldCount) : IEncodeable
        {
            public ExpandedNodeId TypeId => new(9001u, 0);

            public ExpandedNodeId BinaryEncodingId => new(9002u, 0);

            public ExpandedNodeId XmlEncodingId => new(9003u, 0);

            public void Encode(IEncoder encoder)
            {
                encoder.WriteSwitchField(1, out _);
                for (int ii = 0; ii < fieldCount; ii++)
                {
                    written.Value++;
                    encoder.WriteString("Field", "12345678");
                }
            }

            public void Decode(IDecoder decoder)
            {
                throw new NotSupportedException();
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return ReferenceEquals(this, encodeable);
            }

            public object Clone()
            {
                return this;
            }
        }

        private sealed class Harness
        {
            public static readonly DateTime BaseTime = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            public Harness(string userName, RequestEncoding encoding = RequestEncoding.Binary)
            {
                Encoding = encoding;
                m_userName = userName;
                Provider = new InMemoryHistorianProvider(
                    new InMemoryHistorianOptions(),
                    new FakeTimeProvider(BaseTime));
                var continuationPoints = new SessionContinuationPoints(
                    () => NodeId.Null,
                    maxBrowse: 10,
                    maxHistory: 100,
                    store: null);
                var session = new Mock<ISession>();
                session.Setup(s => s.ContinuationPoints).Returns(continuationPoints);
                var server = new Mock<IServerInternal>();
                server.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
                server.Setup(s => s.ServerUris).Returns(new StringTable());
                server.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));
                server.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
                server.Setup(s => s.Telemetry).Returns(new Mock<ITelemetryContext>().Object);
                var capabilities = new Mock<IServerCapabilitiesRegistry>();
                var serverNodeManager = new Mock<IServerNodeManager>();
                serverNodeManager.Setup(s => s.Capabilities).Returns(capabilities.Object);
                server.Setup(s => s.ServerNodeManager).Returns(serverNodeManager.Object);
                server.Setup(s => s.Capabilities).Returns(capabilities.Object);
                AggregateManager = new AggregateManager(server.Object);
                server.Setup(s => s.AggregateManager).Returns(AggregateManager);
                var operation = new OperationContext(
                    new RequestHeader(),
                    new SecureChannelContext("history", new EndpointDescription(), encoding),
                    RequestType.HistoryRead,
                    RequestLifetime.None,
                    session.Object);
                SystemContext = new ServerSystemContext(server.Object, operation);
            }

            public RequestEncoding Encoding { get; }

            public InMemoryHistorianProvider Provider { get; }

            public AggregateManager AggregateManager { get; }

            public ServerSystemContext SystemContext { get; }

            public ref RequestExecutionState Execution => ref SystemContext.OperationContext!.Execution;

            public static DateTime GetModificationTime(int index)
            {
                return BaseTime.AddDays(2).AddMinutes(index);
            }

            /// <summary>
            /// Inserts <paramref name="count"/> values, one per second, each with a
            /// modification of its own.
            /// </summary>
            public NodeId Seed(int count, Func<int, Variant> createValue)
            {
                var nodeId = new NodeId($"budget-{Guid.NewGuid():N}", 1);
                Provider.Register(nodeId);
                for (int ii = 0; ii < count; ii++)
                {
                    var context = new HistorianOperationContext(
                        SystemContext,
                        SystemContext.OperationContext!,
                        null,
                        HistoryUpdateType.Insert);
                    context.DefaultModificationInfo.UserName = m_userName;
                    context.DefaultModificationInfo.ModificationTime = GetModificationTime(ii);
                    ValueTask<HistorianUpdateOutcome<DataValue>> insert = Provider.InsertAsync(
                        context,
                        nodeId,
                        [
                            new DataValue(
                                createValue(ii),
                                StatusCodes.Good,
                                sourceTimestamp: BaseTime.AddSeconds(ii),
                                serverTimestamp: BaseTime.AddSeconds(ii))
                        ],
                        CancellationToken.None);
                    Assert.That(insert.IsCompletedSuccessfully, Is.True);
                }
                return nodeId;
            }

            private readonly string m_userName;
        }
    }
}
