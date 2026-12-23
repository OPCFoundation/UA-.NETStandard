// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: test code; disposables are ownership-transferred to test fixtures or are short-lived,
// making CA2000 noisy without a real leak risk. Disabled file-level for the suite.
#pragma warning disable CA2000
// CA2007: tests run without a SynchronizationContext; ConfigureAwait(false)
// adds noise without a behavioural benefit. Disabled file-level for the suite.
#pragma warning disable CA2007

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Historian.InMemory;

namespace Opc.Ua.Server.Tests.Historian
{
    /// <summary>
    /// Verifies historian provider selection, fallback dispatch, aggregate capability gates, and continuation errors.
    /// </summary>
    [TestFixture]
    [Category("Historian")]
    [Parallelizable(ParallelScope.All)]
    public class HistorianDispatcherBranchTests
    {
        /// <summary>
        /// Verifies that provider resolution prefers the node-manager override.
        /// </summary>
        [Test]
        public void ResolveProviderReturnsNodeManagerOverrideWhenProvided()
        {
            HarnessFixture h = CreateHarness();
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("resolve-override", 1),
                BrowseName = new QualifiedName("Var")
            };

            var sentinel = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(HarnessFixture.BaseTime));
            IHistorianProvider? resolved = HistorianDispatcher.ResolveProvider(
                h.MockServer.Object, node, sentinel);

            Assert.That(resolved, Is.SameAs(sentinel));
        }

        /// <summary>
        /// Verifies that provider resolution falls back to the registry when no override is supplied.
        /// </summary>
        [Test]
        public void ResolveProviderFallsBackToRegistryWhenNoOverride()
        {
            var sentinel = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(HarnessFixture.BaseTime));
            var nodeId = new NodeId("resolve-registry", 1);

            var mockRegistry = new Mock<IHistorianProviderRegistry>();
            mockRegistry.Setup(r => r.Resolve(nodeId)).Returns(sentinel);

            var mockServer = new Mock<IServerInternal>(MockBehavior.Loose);
            mockServer.As<IHistorianRegistryProvider>()
                .Setup(p => p.HistorianRegistry).Returns(mockRegistry.Object);

            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("Var")
            };

            IHistorianProvider? resolved = HistorianDispatcher.ResolveProvider(
                mockServer.Object, node, null);

            Assert.That(resolved, Is.SameAs(sentinel));
        }

        /// <summary>
        /// Verifies that provider resolution returns null when neither an override nor a registry is available.
        /// </summary>
        [Test]
        public void ResolveProviderReturnsNullWhenNoRegistryAndNoOverride()
        {
            HarnessFixture h = CreateHarness();
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("resolve-null", 1),
                BrowseName = new QualifiedName("Var")
            };

            IHistorianProvider? resolved = HistorianDispatcher.ResolveProvider(
                h.MockServer.Object, node, null);

            Assert.That(resolved, Is.Null);
        }

        /// <summary>
        /// Verifies that raw deletion without a data-provider interface returns BadHistoryOperationUnsupported.
        /// </summary>
        [Test]
        public async Task DispatchDeleteRawWithNonDataProviderReturnsHistoryOperationUnsupportedAsync()
        {
            HarnessFixture h = CreateHarness();
            var nodeId = new NodeId("del-raw-nondp", 1);
            BaseDataVariableState node = CreateVariable(nodeId);
            var mockProvider = new Mock<IHistorianProvider>();

            var details = new DeleteRawModifiedDetails
            {
                NodeId = nodeId,
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddMinutes(1),
                IsDeleteModified = false
            };

            var result = new HistoryUpdateResult();
            ServiceResult error = await HistorianDispatcher.DispatchDeleteRawAsync(
                h.SystemContext, mockProvider.Object, node, details, result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported));
        }

        /// <summary>
        /// Verifies that raw deletion completes and propagates the provider's operation status.
        /// </summary>
        [Test]
        public async Task DispatchDeleteRawCompletesAndPropagatesProviderStatusAsync()
        {
            HarnessFixture h = CreateHarness();
            NodeId nodeId = h.SeedSamples(5);
            BaseDataVariableState node = CreateVariable(nodeId);

            var details = new DeleteRawModifiedDetails
            {
                NodeId = nodeId,
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddSeconds(10),
                IsDeleteModified = false
            };

            var result = new HistoryUpdateResult();
            ServiceResult error = await HistorianDispatcher.DispatchDeleteRawAsync(
                h.SystemContext, h.Provider, node, details, result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True);

            // Re-read and verify the range is now empty.
            var readDetails = new ReadRawModifiedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddSeconds(10),
                IsReadModified = false
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };
            var readResult = new HistoryReadResult();
            ServiceResult readError = await HistorianDispatcher.DispatchRawReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, readDetails,
                TimestampsToReturn.Source, readResult, CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(readError), Is.True);
            if (readResult.HistoryData.TryGetValue(out HistoryData? hd))
            {
                Assert.That(hd.DataValues, Is.Empty);
            }
        }

        /// <summary>
        /// Verifies that raw deletion rejects an unspecified or reversed time
        /// range (Part 11 6.9.5.1) without touching the archive.
        /// </summary>
        [TestCase(0, -1)]
        [TestCase(-1, 3)]
        [TestCase(4, 1)]
        public async Task DispatchDeleteRawRejectsInvalidRangeAsync(int startSeconds, int endSeconds)
        {
            HarnessFixture h = CreateHarness();
            NodeId nodeId = h.SeedSamples(5);
            BaseDataVariableState node = CreateVariable(nodeId);

            var details = new DeleteRawModifiedDetails
            {
                NodeId = nodeId,
                StartTime = startSeconds < 0 ? DateTimeUtc.MinValue : HarnessFixture.BaseTime.AddSeconds(startSeconds),
                EndTime = endSeconds < 0 ? DateTimeUtc.MinValue : HarnessFixture.BaseTime.AddSeconds(endSeconds),
                IsDeleteModified = false
            };

            var result = new HistoryUpdateResult();
            ServiceResult error = await HistorianDispatcher.DispatchDeleteRawAsync(
                h.SystemContext, h.Provider, node, details, result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidTimestampArgument));
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidTimestampArgument));
            Assert.That(await ReadRawCountAsync(h, node, nodeId).ConfigureAwait(false), Is.EqualTo(5));
        }

        /// <summary>
        /// Verifies that raw deletion with StartTime == EndTime deletes the
        /// value at StartTime (Part 11 6.9.5.1).
        /// </summary>
        [Test]
        public async Task DispatchDeleteRawEqualTimesDeletesValueAtStartAsync()
        {
            HarnessFixture h = CreateHarness();
            NodeId nodeId = h.SeedSamples(5);
            BaseDataVariableState node = CreateVariable(nodeId);

            var details = new DeleteRawModifiedDetails
            {
                NodeId = nodeId,
                StartTime = HarnessFixture.BaseTime.AddSeconds(2),
                EndTime = HarnessFixture.BaseTime.AddSeconds(2),
                IsDeleteModified = false
            };

            var result = new HistoryUpdateResult();
            ServiceResult error = await HistorianDispatcher.DispatchDeleteRawAsync(
                h.SystemContext, h.Provider, node, details, result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(await ReadRawCountAsync(h, node, nodeId).ConfigureAwait(false), Is.EqualTo(4));
        }

        /// <summary>
        /// Verifies that a raw or modified deletion that finds nothing in the
        /// range reports BadNoData (Part 11 6.9.5.2 and 6.9.5.3).
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DispatchDeleteRawOfEmptyRangeReturnsBadNoDataAsync(bool isDeleteModified)
        {
            HarnessFixture h = CreateHarness();
            NodeId nodeId = h.SeedSamples(5);
            BaseDataVariableState node = CreateVariable(nodeId);

            var details = new DeleteRawModifiedDetails
            {
                NodeId = nodeId,
                StartTime = HarnessFixture.BaseTime.AddHours(1),
                EndTime = HarnessFixture.BaseTime.AddHours(2),
                IsDeleteModified = isDeleteModified
            };

            var result = new HistoryUpdateResult();
            ServiceResult error = await HistorianDispatcher.DispatchDeleteRawAsync(
                h.SystemContext, h.Provider, node, details, result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadNoData));
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNoData));
            Assert.That(await ReadRawCountAsync(h, node, nodeId).ConfigureAwait(false), Is.EqualTo(5));
        }

        private static async Task<int> ReadRawCountAsync(
            HarnessFixture h,
            BaseDataVariableState node,
            NodeId nodeId)
        {
            var readDetails = new ReadRawModifiedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddSeconds(10),
                IsReadModified = false
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };
            var readResult = new HistoryReadResult();
            ServiceResult readError = await HistorianDispatcher.DispatchRawReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, readDetails,
                TimestampsToReturn.Source, readResult, CancellationToken.None).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(readError), Is.True);
            return readResult.HistoryData.TryGetValue(out HistoryData? hd) ? hd.DataValues.Count : 0;
        }

        /// <summary>
        /// Verifies that at-time deletion without a data-provider interface returns BadHistoryOperationUnsupported.
        /// </summary>
        [Test]
        public async Task DispatchDeleteAtTimeWithNonDataProviderReturnsBadHistoryOperationUnsupportedAsync()
        {
            HarnessFixture h = CreateHarness();
            var nodeId = new NodeId("del-at-nondp", 1);
            BaseDataVariableState node = CreateVariable(nodeId);
            var mockProvider = new Mock<IHistorianProvider>();

            var details = new DeleteAtTimeDetails
            {
                NodeId = nodeId,
                ReqTimes = new DateTimeUtc[] { HarnessFixture.BaseTime }
            };

            var result = new HistoryUpdateResult();
            ServiceResult error = await HistorianDispatcher.DispatchDeleteAtTimeAsync(
                h.SystemContext, mockProvider.Object, node, details, result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported));
        }

        /// <summary>
        /// Verifies that at-time deletion reports separate statuses for found and missing timestamps.
        /// </summary>
        [Test]
        public async Task DispatchDeleteAtTimeMixedFoundNotFoundProducesPerTimestampStatusAsync()
        {
            HarnessFixture h = CreateHarness();
            var nodeId = new NodeId($"del-at-mixed-{Guid.NewGuid():N}", 1);
            h.Provider.Register(nodeId);

            DateTime t0 = HarnessFixture.BaseTime;
            DateTime t1 = HarnessFixture.BaseTime.AddSeconds(1);
            DateTime t2 = HarnessFixture.BaseTime.AddSeconds(2);

            var seedValues = new List<DataValue>
            {
                new(new Variant(10), StatusCodes.Good, sourceTimestamp: t0, serverTimestamp: t0),
                new(new Variant(20), StatusCodes.Good, sourceTimestamp: t1, serverTimestamp: t1),
                new(new Variant(30), StatusCodes.Good, sourceTimestamp: t2, serverTimestamp: t2)
            };
            HistorianOperationContext ctx = HarnessFixture.CreateContext(h.SystemContext);
            await h.Provider.InsertAsync(ctx, nodeId, seedValues, CancellationToken.None).ConfigureAwait(false);

            DateTime unknown1 = HarnessFixture.BaseTime.AddSeconds(100);
            DateTime unknown2 = HarnessFixture.BaseTime.AddSeconds(200);

            var details = new DeleteAtTimeDetails
            {
                NodeId = nodeId,
                ReqTimes = new DateTimeUtc[] { t0, unknown1, t1, unknown2 }
            };

            BaseDataVariableState node = CreateVariable(nodeId);
            var result = new HistoryUpdateResult();
            ServiceResult error = await HistorianDispatcher.DispatchDeleteAtTimeAsync(
                h.SystemContext, h.Provider, node, details, result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.OperationResults, Has.Count.EqualTo(4));
            Assert.That(StatusCode.IsGood(result.OperationResults[0]), Is.True);
            Assert.That(result.OperationResults[1], Is.EqualTo(StatusCodes.BadNoEntryExists));
            Assert.That(StatusCode.IsGood(result.OperationResults[2]), Is.True);
            Assert.That(result.OperationResults[3], Is.EqualTo(StatusCodes.BadNoEntryExists));
        }

        /// <summary>
        /// Verifies that an unsupported processed aggregate returns BadAggregateNotSupported.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadAggregateNotSupportedReturnsBadAggregateNotSupportedAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            NodeId nodeId = h.SeedSamples(5);
            BaseDataVariableState node = CreateVariable(nodeId);

            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddMinutes(1),
                ProcessingInterval = 10000
            };

            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            var bogusAggregateId = new NodeId("not-an-aggregate", 1);

            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, details,
                bogusAggregateId, TimestampsToReturn.Source, result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadAggregateNotSupported));
        }

        /// <summary>
        /// Verifies that a positive ProcessingInterval shorter than one tick is
        /// rejected instead of producing zero-width slices up to the output cap.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadSubTickIntervalReturnsBadAggregateInvalidInputsAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            NodeId nodeId = h.SeedSamples(5);
            BaseDataVariableState node = CreateVariable(nodeId);

            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddMinutes(1),
                ProcessingInterval = 0.00001
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };
            var result = new HistoryReadResult();

            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, details,
                ObjectIds.AggregateFunction_Average, TimestampsToReturn.Source, result,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadAggregateInvalidInputs));
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadAggregateInvalidInputs));
        }

        /// <summary>
        /// Verifies that an unsupported aggregate is rejected without invoking the native processed provider.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadUnsupportedAggregateDoesNotInvokeNativeProviderAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            var nodeId = new NodeId("native-unsupported", 1);
            BaseDataVariableState node = CreateVariable(nodeId);
            var provider = new Mock<IHistorianProvider>();
            provider
                .Setup(value => value.GetCapabilitiesAsync(
                    nodeId,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(
                    HistorianNodeCapabilities.ReadOnly));
            Mock<IHistorianProcessedProvider> processedProvider =
                provider.As<IHistorianProcessedProvider>();
            processedProvider
                .Setup(value => value.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianProcessedReadRequest>(),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianPage<DataValue>>(
                    HistorianPage<DataValue>.Empty));
            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddMinutes(1),
                ProcessingInterval = 10000
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId
            };
            var result = new HistoryReadResult();

            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext,
                provider.Object,
                node,
                nodeToRead,
                details,
                new NodeId("unsupported", 1),
                TimestampsToReturn.Source,
                result,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(
                error.StatusCode,
                Is.EqualTo(StatusCodes.BadAggregateNotSupported));
            processedProvider.Verify(
                value => value.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianProcessedReadRequest>(),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// Verifies that a supported aggregate invokes the native processed provider.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadSupportedAggregateInvokesNativeProviderAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            var aggregateId = new NodeId("native-supported", 1);
            await h.RegisterAggregateAsync(aggregateId).ConfigureAwait(false);
            var nodeId = new NodeId("native-supported-node", 1);
            BaseDataVariableState node = CreateVariable(nodeId);
            var provider = new Mock<IHistorianProvider>();
            provider
                .Setup(value => value.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            provider
                .Setup(value => value.GetCapabilitiesAsync(
                    nodeId,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(
                    HistorianNodeCapabilities.ReadOnly));
            Mock<IHistorianProcessedProvider> processedProvider =
                provider.As<IHistorianProcessedProvider>();
            processedProvider
                .Setup(value => value.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.Is<HistorianProcessedReadRequest>(
                        request => request.AggregateId == aggregateId),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianPage<DataValue>>(
                    HistorianPage<DataValue>.Empty));
            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddMinutes(1),
                ProcessingInterval = 10000
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId
            };
            var result = new HistoryReadResult();

            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext,
                provider.Object,
                node,
                nodeToRead,
                details,
                aggregateId,
                TimestampsToReturn.Source,
                result,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            processedProvider.Verify(
                value => value.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.Is<HistorianProcessedReadRequest>(
                        request => request.AggregateId == aggregateId),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }

        /// <summary>
        /// Verifies that a processed continuation uses its persisted aggregate for capability validation.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadContinuationUsesPersistedAggregateForSupportGateAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            var aggregateId = new NodeId("continued-supported", 1);
            await h.RegisterAggregateAsync(aggregateId).ConfigureAwait(false);
            var nodeId = new NodeId("continued-node", 1);
            BaseDataVariableState node = CreateVariable(nodeId);
            var provider = new Mock<IHistorianProvider>();
            provider
                .Setup(value => value.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            provider
                .Setup(value => value.GetCapabilitiesAsync(
                    nodeId,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(
                    HistorianNodeCapabilities.ReadOnly));
            Mock<IHistorianProcessedProvider> processedProvider =
                provider.As<IHistorianProcessedProvider>();
            var token = new HistorianResumeToken(
                ByteString.From(new byte[] { 1 }));
            processedProvider
                .SetupSequence(value => value.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianProcessedReadRequest>(),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianPage<DataValue>>(
                    new HistorianPage<DataValue>(
                        [new DataValue(new Variant(1), StatusCodes.Good)],
                        token)))
                .Returns(new ValueTask<HistorianPage<DataValue>>(
                    HistorianPage<DataValue>.Empty));
            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddMinutes(1),
                ProcessingInterval = 10000
            };
            var firstNodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId
            };
            var firstResult = new HistoryReadResult();

            ServiceResult firstError =
                await HistorianDispatcher.DispatchProcessedReadAsync(
                    h.SystemContext,
                    provider.Object,
                    node,
                    firstNodeToRead,
                    details,
                    aggregateId,
                    TimestampsToReturn.Source,
                    firstResult,
                    CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(firstError), Is.True);
            Assert.That(firstResult.ContinuationPoint.IsEmpty, Is.False);

            var continuedNodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = firstResult.ContinuationPoint
            };
            var continuedResult = new HistoryReadResult();
            ServiceResult continuedError =
                await HistorianDispatcher.DispatchProcessedReadAsync(
                    h.SystemContext,
                    provider.Object,
                    node,
                    continuedNodeToRead,
                    details,
                    new NodeId("wire-unsupported", 1),
                    TimestampsToReturn.Source,
                    continuedResult,
                    CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(continuedError), Is.True);
            processedProvider.Verify(
                value => value.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.Is<HistorianProcessedReadRequest>(
                        request => request.AggregateId == aggregateId),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }

        /// <summary>
        /// Verifies that failed capability lookup restores a claimed processed-history continuation.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadRestoresClaimedContinuationWhenCapabilityLookupFailsAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            var aggregateId = new NodeId("continued-capability", 1);
            await h.RegisterAggregateAsync(aggregateId).ConfigureAwait(false);
            var nodeId = new NodeId("continued-capability-node", 1);
            BaseDataVariableState node = CreateVariable(nodeId);
            var provider = new Mock<IHistorianProvider>();
            provider
                .Setup(value => value.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            provider
                .SetupSequence(value => value.GetCapabilitiesAsync(
                    nodeId,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(
                    HistorianNodeCapabilities.ReadOnly))
                .Throws(new ServiceResultException(
                    StatusCodes.BadCommunicationError))
                .Returns(new ValueTask<HistorianNodeCapabilities>(
                    HistorianNodeCapabilities.ReadOnly));
            Mock<IHistorianProcessedProvider> processedProvider =
                provider.As<IHistorianProcessedProvider>();
            var token = new HistorianResumeToken(
                ByteString.From([1]));
            processedProvider
                .SetupSequence(value => value.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianProcessedReadRequest>(),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianPage<DataValue>>(
                    new HistorianPage<DataValue>(
                    [
                        new DataValue(
                            new Variant(1),
                            StatusCodes.Good)
                    ],
                    token)))
                .Returns(new ValueTask<HistorianPage<DataValue>>(
                    HistorianPage<DataValue>.Empty));
            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddMinutes(1),
                ProcessingInterval = 10000
            };
            var firstNodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId
            };
            var firstResult = new HistoryReadResult();
            ServiceResult firstError =
                await HistorianDispatcher.DispatchProcessedReadAsync(
                    h.SystemContext,
                    provider.Object,
                    node,
                    firstNodeToRead,
                    details,
                    aggregateId,
                    TimestampsToReturn.Source,
                    firstResult,
                    CancellationToken.None).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(firstError), Is.True);
            Assert.That(firstResult.ContinuationPoint.IsEmpty, Is.False);
            var continuedNodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = firstResult.ContinuationPoint
            };

            ServiceResultException exception = await Assert.ThrowsAsync<
                ServiceResultException>(
                async () => await HistorianDispatcher.DispatchProcessedReadAsync(
                    h.SystemContext,
                    provider.Object,
                    node,
                    continuedNodeToRead,
                    details,
                    aggregateId,
                    TimestampsToReturn.Source,
                    new HistoryReadResult(),
                    CancellationToken.None).ConfigureAwait(false));
            Assert.That(
                exception.StatusCode,
                Is.EqualTo(StatusCodes.BadCommunicationError));

            var retryResult = new HistoryReadResult();
            ServiceResult retryError =
                await HistorianDispatcher.DispatchProcessedReadAsync(
                    h.SystemContext,
                    provider.Object,
                    node,
                    continuedNodeToRead,
                    details,
                    aggregateId,
                    TimestampsToReturn.Source,
                    retryResult,
                    CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(retryError), Is.True);
            Assert.That(retryResult.ContinuationPoint.IsEmpty, Is.True);
            processedProvider.Verify(
                value => value.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianProcessedReadRequest>(),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }

        /// <summary>
        /// Verifies that AnnotationCount dispatch counts annotations in each processing interval.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadAnnotationCountCountsAnnotationsPerIntervalAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            await h.RegisterAggregateAsync(
                ObjectIds.AggregateFunction_AnnotationCount).ConfigureAwait(false);
            var nodeId = new NodeId($"anncount-{Guid.NewGuid():N}", 1);
            h.Provider.Register(nodeId);

            HistorianOperationContext context = HarnessFixture.CreateContext(h.SystemContext);

            // Raw samples that AnnotationCount must ignore (one per second for 30 s).
            var samples = new List<DataValue>();
            for (int i = 0; i < 30; i++)
            {
                DateTime ts = HarnessFixture.BaseTime.AddSeconds(i);
                samples.Add(new DataValue(new Variant((double)i), StatusCodes.Good, ts, ts));
            }
            await h.Provider.InsertAsync(context, nodeId, samples, CancellationToken.None).ConfigureAwait(false);

            // Annotations: 3 in [0,10) s, 1 in [10,20) s, 0 in [20,30) s.
            var annotations = new List<Annotation>
            {
                new() { Message = "a", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(2) },
                new() { Message = "b", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(5) },
                new() { Message = "c", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(8) },
                new() { Message = "d", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(15) }
            };
            await h.Provider.InsertAnnotationsAsync(context, nodeId, annotations, CancellationToken.None).ConfigureAwait(false);

            BaseDataVariableState node = CreateVariable(nodeId);
            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddSeconds(30),
                ProcessingInterval = 10000
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, details,
                ObjectIds.AggregateFunction_AnnotationCount, TimestampsToReturn.Source,
                result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? hd), Is.True);
            DataValue[]? values = hd!.DataValues.ToArray();
            Assert.That(values, Is.Not.Null.And.Length.EqualTo(3));

            int[] expected = [3, 1, 0];
            for (int i = 0; i < 3; i++)
            {
                Assert.That(values![i].WrappedValue.TryGetValue(out int count), Is.True);
                Assert.That(count, Is.EqualTo(expected[i]), $"annotation count for interval {i}");
                Assert.That(
                    values[i].SourceTimestamp.ToDateTime(),
                    Is.EqualTo(HarnessFixture.BaseTime.AddSeconds(i * 10)));
                Assert.That(StatusCode.IsGood(values[i].StatusCode), Is.True);

                // §5.3.3.2: the last interval overlaps the end of data (29 s), so it is Partial.
                Assert.That(
                    values[i].StatusCode.AggregateBits,
                    Is.EqualTo(i == 2
                        ? AggregateBits.Calculated | AggregateBits.Partial
                        : AggregateBits.Calculated));
            }
        }

        /// <summary>
        /// Verifies that AnnotationCount returns Bad_NoData for intervals entirely before the start or
        /// after the end of data and sets the Partial bit on the interval that overlaps the end of
        /// data (Part 13 §5.4.3.20, §5.3.3.2).
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadAnnotationCountReportsIntervalsOutsideDataAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            await h.RegisterAggregateAsync(
                ObjectIds.AggregateFunction_AnnotationCount).ConfigureAwait(false);
            var nodeId = new NodeId($"anncount-edges-{Guid.NewGuid():N}", 1);
            h.Provider.Register(nodeId);

            HistorianOperationContext context = HarnessFixture.CreateContext(h.SystemContext);

            // Raw data from 10 s to 29 s.
            var samples = new List<DataValue>();
            for (int i = 10; i < 30; i++)
            {
                DateTime ts = HarnessFixture.BaseTime.AddSeconds(i);
                samples.Add(new DataValue(new Variant((double)i), StatusCodes.Good, ts, ts));
            }
            await h.Provider.InsertAsync(context, nodeId, samples, CancellationToken.None).ConfigureAwait(false);

            var annotations = new List<Annotation>
            {
                new() { Message = "a", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(12) },
                new() { Message = "b", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(15) },
                new() { Message = "c", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(25) }
            };
            await h.Provider.InsertAnnotationsAsync(context, nodeId, annotations, CancellationToken.None).ConfigureAwait(false);

            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddSeconds(40),
                ProcessingInterval = 10000
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, h.Provider, CreateVariable(nodeId), nodeToRead, details,
                ObjectIds.AggregateFunction_AnnotationCount, TimestampsToReturn.Source,
                result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? hd), Is.True);
            DataValue[] values = hd!.DataValues.ToArray()!;
            Assert.That(values, Has.Length.EqualTo(4));

            // [0,10) is before the start of data and [30,40) after the end of data.
            Assert.That(values[0].StatusCode.Code, Is.EqualTo(StatusCodes.BadNoData));
            Assert.That(values[3].StatusCode.Code, Is.EqualTo(StatusCodes.BadNoData));

            // [10,20) starts at the start of data; [20,30) overlaps the end of data (29 s).
            Assert.That(values[1].WrappedValue.TryGetValue(out int first), Is.True);
            Assert.That(first, Is.EqualTo(2));
            Assert.That(values[1].StatusCode.CodeBits, Is.EqualTo(StatusCodes.Good));
            Assert.That(values[1].StatusCode.AggregateBits, Is.EqualTo(AggregateBits.Calculated));
            Assert.That(values[2].WrappedValue.TryGetValue(out int second), Is.True);
            Assert.That(second, Is.EqualTo(1));
            Assert.That(values[2].StatusCode.CodeBits, Is.EqualTo(StatusCodes.Good));
            Assert.That(
                values[2].StatusCode.AggregateBits,
                Is.EqualTo(AggregateBits.Calculated | AggregateBits.Partial));
            for (int i = 0; i < values.Length; i++)
            {
                Assert.That(
                    values[i].SourceTimestamp.ToDateTime(),
                    Is.EqualTo(HarnessFixture.BaseTime.AddSeconds(i * 10)));
            }
        }

        /// <summary>
        /// Verifies that annotations outside the requested window count as data, so a window between
        /// two annotations returns calculated zeros instead of Bad_NoData (Part 13 §5.4.3.20).
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadAnnotationCountBetweenAnnotationsReturnsZerosAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            await h.RegisterAggregateAsync(
                ObjectIds.AggregateFunction_AnnotationCount).ConfigureAwait(false);
            var nodeId = new NodeId($"anncount-between-{Guid.NewGuid():N}", 1);
            h.Provider.Register(nodeId);

            HistorianOperationContext context = HarnessFixture.CreateContext(h.SystemContext);
            var annotations = new List<Annotation>
            {
                new() { Message = "a", UserName = "t", AnnotationTime = HarnessFixture.BaseTime },
                new() { Message = "b", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(100) }
            };
            await h.Provider.InsertAnnotationsAsync(context, nodeId, annotations, CancellationToken.None).ConfigureAwait(false);

            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime.AddSeconds(40),
                EndTime = HarnessFixture.BaseTime.AddSeconds(60),
                ProcessingInterval = 10000
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, h.Provider, CreateVariable(nodeId), nodeToRead, details,
                ObjectIds.AggregateFunction_AnnotationCount, TimestampsToReturn.Source,
                result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? hd), Is.True);
            DataValue[] values = hd!.DataValues.ToArray()!;
            Assert.That(values, Has.Length.EqualTo(2));
            foreach (DataValue value in values)
            {
                Assert.That(value.StatusCode.CodeBits, Is.EqualTo(StatusCodes.Good));
                Assert.That(value.StatusCode.AggregateBits, Is.EqualTo(AggregateBits.Calculated));
                Assert.That(value.WrappedValue.TryGetValue(out int count), Is.True);
                Assert.That(count, Is.Zero);
            }
        }

        /// <summary>
        /// Verifies that AnnotationCount without an annotation provider returns BadAggregateNotSupported.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadAnnotationCountWithoutAnnotationProviderReturnsBadAggregateNotSupportedAsync()
        {
            HarnessFixture h = CreateHarness();
            var nodeId = new NodeId($"anncount-noann-{Guid.NewGuid():N}", 1);
            BaseDataVariableState node = CreateVariable(nodeId);

            // A provider that implements neither IHistorianProcessedProvider nor
            // IHistorianAnnotationProvider must report AnnotationCount as unsupported.
            var bareProvider = new Mock<IHistorianProvider>();

            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddSeconds(30),
                ProcessingInterval = 10000,
                AggregateConfiguration = new AggregateConfiguration
                {
                    PercentDataBad = 100,
                    PercentDataGood = 100
                }
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, bareProvider.Object, node, nodeToRead, details,
                ObjectIds.AggregateFunction_AnnotationCount, TimestampsToReturn.Source,
                result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadAggregateNotSupported));
        }

        /// <summary>
        /// Verifies that a zero AnnotationCount interval returns a single whole-range bucket.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadAnnotationCountWithZeroIntervalReturnsSingleBucketAsync()
        {
            // §5.4.3.1: ProcessingInterval == 0 → one aggregate over the entire range.
            HarnessFixture h = CreateHarnessWithAggregateManager();
            await h.RegisterAggregateAsync(
                ObjectIds.AggregateFunction_AnnotationCount).ConfigureAwait(false);
            var nodeId = new NodeId($"anncount-zero-{Guid.NewGuid():N}", 1);
            h.Provider.Register(nodeId);

            HistorianOperationContext context = HarnessFixture.CreateContext(h.SystemContext);
            var annotations = new List<Annotation>
            {
                new() { Message = "x", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(1) },
                new() { Message = "y", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(2) },
                new() { Message = "z", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(3) }
            };
            await h.Provider.InsertAnnotationsAsync(context, nodeId, annotations, CancellationToken.None).ConfigureAwait(false);

            BaseDataVariableState node = CreateVariable(nodeId);
            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddSeconds(30),
                ProcessingInterval = 0
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, details,
                ObjectIds.AggregateFunction_AnnotationCount, TimestampsToReturn.Source,
                result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? hd), Is.True);
            DataValue[]? values = hd!.DataValues.ToArray();
            Assert.That(values, Is.Not.Null.And.Length.EqualTo(1));
            Assert.That(values![0].WrappedValue.TryGetValue(out int count), Is.True);
            Assert.That(count, Is.EqualTo(3));

            // §5.3.3.2: the only data (the annotations at 1-3 s) starts and ends inside the
            // interval, so it is Partial.
            Assert.That(
                values[0].StatusCode.AggregateBits,
                Is.EqualTo(AggregateBits.Calculated | AggregateBits.Partial));
        }

        /// <summary>
        /// Verifies that reverse AnnotationCount dispatch returns processing buckets.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadAnnotationCountReverseTimeReturnsBucketsAsync()
        {
            // §5.4.3.1: reverse time (start > end). Result is timestamped with each interval's
            // (later) start time and walks backward toward end.
            HarnessFixture h = CreateHarnessWithAggregateManager();
            await h.RegisterAggregateAsync(
                ObjectIds.AggregateFunction_AnnotationCount).ConfigureAwait(false);
            var nodeId = new NodeId($"anncount-reverse-{Guid.NewGuid():N}", 1);
            h.Provider.Register(nodeId);

            HistorianOperationContext context = HarnessFixture.CreateContext(h.SystemContext);
            var annotations = new List<Annotation>
            {
                new() { Message = "a", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(2) },
                new() { Message = "b", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(5) },
                new() { Message = "c", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(8) },
                new() { Message = "d", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(15) },
                new() { Message = "included-start", UserName = "t", AnnotationTime = HarnessFixture.BaseTime.AddSeconds(30) },
                new() { Message = "excluded-end", UserName = "t", AnnotationTime = HarnessFixture.BaseTime }
            };
            await h.Provider.InsertAnnotationsAsync(context, nodeId, annotations, CancellationToken.None).ConfigureAwait(false);

            BaseDataVariableState node = CreateVariable(nodeId);
            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime.AddSeconds(30),
                EndTime = HarnessFixture.BaseTime,
                ProcessingInterval = 10000
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, details,
                ObjectIds.AggregateFunction_AnnotationCount, TimestampsToReturn.Source,
                result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? hd), Is.True);
            DataValue[]? values = hd!.DataValues.ToArray();
            Assert.That(values, Is.Not.Null.And.Length.EqualTo(3));

            int total = 0;
            foreach (DataValue v in values!)
            {
                Assert.That(v.WrappedValue.TryGetValue(out int count), Is.True);
                total += count;
            }
            Assert.That(total, Is.EqualTo(5),
                "Reverse-time AnnotationCount includes StartTime and excludes EndTime.");
        }

        /// <summary>
        /// Verifies that AnnotationCount includes an annotation at the maximum start timestamp.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadAnnotationCountIncludesMaximumStartTimeAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            await h.RegisterAggregateAsync(
                ObjectIds.AggregateFunction_AnnotationCount).ConfigureAwait(false);
            var nodeId = new NodeId($"anncount-max-start-{Guid.NewGuid():N}", 1);
            h.Provider.Register(nodeId);
            HistorianOperationContext context =
                HarnessFixture.CreateContext(h.SystemContext);
            DateTimeUtc startTime = DateTimeUtc.MaxValue;
            DateTimeUtc endTime = new(
                DateTime.MaxValue.AddSeconds(-10));
            await h.Provider.InsertAnnotationsAsync(
                context,
                nodeId,
                [
                    new Annotation
                    {
                        Message = "included",
                        AnnotationTime = startTime
                    },
                    new Annotation
                    {
                        Message = "excluded",
                        AnnotationTime = endTime
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            var result = new HistoryReadResult();

            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext,
                h.Provider,
                CreateVariable(nodeId),
                new HistoryReadValueId
                {
                    NodeId = nodeId
                },
                new ReadProcessedDetails
                {
                    StartTime = startTime,
                    EndTime = endTime,
                    ProcessingInterval = 0
                },
                ObjectIds.AggregateFunction_AnnotationCount,
                TimestampsToReturn.Source,
                result,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? history), Is.True);
            Assert.That(history!.DataValues, Has.Count.EqualTo(1));
            Assert.That(history.DataValues[0].WrappedValue.TryGetValue(out int count), Is.True);
            Assert.That(count, Is.EqualTo(1));
        }

        /// <summary>
        /// Verifies that AnnotationCount paging advances from the maximum start timestamp.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadAnnotationCountAdvancesFromMaximumStartTimeAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            await h.RegisterAggregateAsync(
                ObjectIds.AggregateFunction_AnnotationCount).ConfigureAwait(false);
            var nodeId = new NodeId($"anncount-max-interval-{Guid.NewGuid():N}", 1);
            h.Provider.Register(nodeId);
            HistorianOperationContext context =
                HarnessFixture.CreateContext(h.SystemContext);
            DateTimeUtc startTime = DateTimeUtc.MaxValue;
            var maximum = startTime.ToDateTime();
            DateTimeUtc middle = new(
                maximum.AddMilliseconds(-5));
            DateTimeUtc endTime = new(
                maximum.AddMilliseconds(-10));
            await h.Provider.InsertAnnotationsAsync(
                context,
                nodeId,
                [
                    new Annotation
                    {
                        Message = "first",
                        AnnotationTime = startTime
                    },
                    new Annotation
                    {
                        Message = "second",
                        AnnotationTime = middle
                    },
                    new Annotation
                    {
                        Message = "excluded",
                        AnnotationTime = endTime
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            var result = new HistoryReadResult();

            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext,
                h.Provider,
                CreateVariable(nodeId),
                new HistoryReadValueId
                {
                    NodeId = nodeId
                },
                new ReadProcessedDetails
                {
                    StartTime = startTime,
                    EndTime = endTime,
                    ProcessingInterval = 5
                },
                ObjectIds.AggregateFunction_AnnotationCount,
                TimestampsToReturn.Source,
                result,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? history), Is.True);
            Assert.That(history!.DataValues, Has.Count.EqualTo(2));
            Assert.That(history.DataValues[0].WrappedValue.TryGetValue(out int first), Is.True);
            Assert.That(history.DataValues[1].WrappedValue.TryGetValue(out int second), Is.True);
            Assert.That(first, Is.EqualTo(1));
            Assert.That(second, Is.EqualTo(1));
        }

        /// <summary>
        /// Verifies that AnnotationCount returns Bad_NoData buckets when the node has neither raw
        /// data nor annotations, because every interval is outside the (empty) data.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadAnnotationCountWithoutDataReturnsBadNoDataAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            await h.RegisterAggregateAsync(
                ObjectIds.AggregateFunction_AnnotationCount).ConfigureAwait(false);
            var nodeId = new NodeId($"anncount-empty-{Guid.NewGuid():N}", 1);
            h.Provider.Register(nodeId);

            BaseDataVariableState node = CreateVariable(nodeId);
            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddSeconds(20),
                ProcessingInterval = 10000
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, details,
                ObjectIds.AggregateFunction_AnnotationCount, TimestampsToReturn.Source,
                result, CancellationToken.None).ConfigureAwait(false);

            // §5.4.3.20: Bad_NoData before the start of data and after the end of data.
            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? hd), Is.True);
            DataValue[]? values = hd!.DataValues.ToArray();
            Assert.That(values, Is.Not.Null.And.Length.EqualTo(2));
            foreach (DataValue v in values!)
            {
                Assert.That(v.WrappedValue.IsNull, Is.True);
                Assert.That(v.StatusCode.Code, Is.EqualTo(StatusCodes.BadNoData));
            }
        }

        /// <summary>
        /// Verifies that processed reads with equal start and end times return BadInvalidArgument.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadWithEqualStartAndEndTimeReturnsBadInvalidArgumentAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            NodeId nodeId = h.SeedSamples(5);
            BaseDataVariableState node = CreateVariable(nodeId);

            // Part 11 v1.05.07 §6.5.4.2: a zero-width time domain (StartTime == EndTime) has no
            // meaningful interpretation, so the Server shall return Bad_InvalidArgument. The guard
            // fires before aggregate/config resolution, so even a valid aggregate is rejected.
            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime,
                ProcessingInterval = 10000
            };

            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, details,
                ObjectIds.AggregateFunction_Average, TimestampsToReturn.Source,
                result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        /// <summary>
        /// Verifies that invalid processed-history intervals return BadInvalidArgument.
        /// </summary>
        [TestCase(-1d)]
        [TestCase(double.NaN)]
        [TestCase(double.NegativeInfinity)]
        [TestCase(double.PositiveInfinity)]
        public async Task DispatchProcessedReadWithInvalidProcessingIntervalReturnsBadInvalidArgumentAsync(
            double processingInterval)
        {
            HarnessFixture h = CreateHarness();
            var nodeId = new NodeId($"negative-interval-{Guid.NewGuid():N}", 1);
            BaseDataVariableState node = CreateVariable(nodeId);
            var provider = new Mock<IHistorianProvider>();
            Mock<IHistorianProcessedProvider> processedProvider =
                provider.As<IHistorianProcessedProvider>();
            processedProvider
                .Setup(p => p.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianProcessedReadRequest>(),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianPage<DataValue>>(HistorianPage<DataValue>.Empty));

            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime,
                EndTime = HarnessFixture.BaseTime.AddMinutes(1),
                ProcessingInterval = processingInterval,
                AggregateConfiguration = new AggregateConfiguration
                {
                    PercentDataBad = 100,
                    PercentDataGood = 100
                }
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext,
                provider.Object,
                node,
                nodeToRead,
                details,
                ObjectIds.AggregateFunction_Average,
                TimestampsToReturn.Source,
                result,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            processedProvider.Verify(
                p => p.ReadProcessedAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianProcessedReadRequest>(),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// Verifies that reverse processed-history ranges are not rejected as invalid arguments.
        /// </summary>
        [Test]
        public async Task DispatchProcessedReadWithReverseTimeRangeIsNotRejectedAsInvalidArgumentAsync()
        {
            HarnessFixture h = CreateHarnessWithAggregateManager();
            NodeId nodeId = h.SeedSamples(5);
            BaseDataVariableState node = CreateVariable(nodeId);

            // Part 11 v1.05.07 §6.5.4.2 explicitly permits a reverse time domain (EndTime less than
            // StartTime). The zero-width-domain guard must only trigger on equality, so a reverse
            // range must fall through to normal aggregate resolution (here Bad_AggregateNotSupported
            // because no factory is registered in this harness) rather than Bad_InvalidArgument.
            var details = new ReadProcessedDetails
            {
                StartTime = HarnessFixture.BaseTime.AddMinutes(1),
                EndTime = HarnessFixture.BaseTime,
                ProcessingInterval = 10000
            };

            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchProcessedReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, details,
                ObjectIds.AggregateFunction_Average, TimestampsToReturn.Source,
                result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.Not.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadAggregateNotSupported));
        }

        /// <summary>
        /// Verifies that at-time fallback dispatch interpolates between raw samples.
        /// </summary>
        [Test]
        public async Task DispatchAtTimeReadInterpolatesBetweenSamplesAsync()
        {
            HarnessFixture h = CreateHarness();
            var nodeId = new NodeId($"at-time-interp-{Guid.NewGuid():N}", 1);
            h.Provider.Register(nodeId);

            DateTime t10 = HarnessFixture.BaseTime.AddSeconds(10);
            DateTime t20 = HarnessFixture.BaseTime.AddSeconds(20);

            var seedValues = new List<DataValue>
            {
                new(new Variant(100.0), StatusCodes.Good, sourceTimestamp: t10, serverTimestamp: t10),
                new(new Variant(200.0), StatusCodes.Good, sourceTimestamp: t20, serverTimestamp: t20)
            };
            HistorianOperationContext ctx = HarnessFixture.CreateContext(h.SystemContext);
            await h.Provider.InsertAsync(ctx, nodeId, seedValues, CancellationToken.None).ConfigureAwait(false);

            BaseDataVariableState node = CreateVariable(nodeId);
            DateTime t15 = HarnessFixture.BaseTime.AddSeconds(15);

            var details = new ReadAtTimeDetails
            {
                ReqTimes = new DateTimeUtc[] { t15 },
                UseSimpleBounds = false
            };

            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchAtTimeReadAsync(
                h.SystemContext, h.Provider, node, nodeToRead, details,
                TimestampsToReturn.Source, result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(error), Is.True);
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? hd), Is.True);
            DataValue[]? values = hd!.DataValues.ToArray();
            Assert.That(values, Is.Not.Null.And.Length.EqualTo(1));
            Assert.That(values![0].SourceTimestamp.ToDateTime(), Is.EqualTo(t15));
            Assert.That(StatusCode.IsGood(values[0].StatusCode), Is.True);
            Assert.That(
                values[0].StatusCode.AggregateBits,
                Is.EqualTo(AggregateBits.Interpolated));
            double interpolated = Convert.ToDouble(values[0].WrappedValue.AsBoxedObject(), CultureInfo.InvariantCulture);
            Assert.That(interpolated, Is.EqualTo(150.0).Within(0.01));
        }

        /// <summary>
        /// Verifies that at-time reads without a data provider return BadHistoryOperationUnsupported.
        /// </summary>
        [Test]
        public async Task DispatchAtTimeReadWithoutDataProviderReturnsBadHistoryOperationUnsupportedAsync()
        {
            HarnessFixture h = CreateHarness();
            var nodeId = new NodeId("at-time-nondp", 1);
            BaseDataVariableState node = CreateVariable(nodeId);
            var mockProvider = new Mock<IHistorianProvider>();

            var details = new ReadAtTimeDetails
            {
                ReqTimes = new DateTimeUtc[] { HarnessFixture.BaseTime },
                UseSimpleBounds = false
            };

            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId,
                ContinuationPoint = ByteString.Empty
            };

            var result = new HistoryReadResult();
            ServiceResult error = await HistorianDispatcher.DispatchAtTimeReadAsync(
                h.SystemContext, mockProvider.Object, node, nodeToRead, details,
                TimestampsToReturn.Source, result, CancellationToken.None).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported));
        }

        /// <summary>
        /// Verifies that at-time dispatch rejects a provider result count that differs from the requested count.
        /// </summary>
        [Test]
        public async Task DispatchAtTimeReadRejectsMismatchedProviderCountAsync()
        {
            HarnessFixture h = CreateHarness();
            var nodeId = new NodeId("at-time-count", 1);
            BaseDataVariableState node = CreateVariable(nodeId);
            var provider = new Mock<IHistorianProvider>();
            provider
                .Setup(value => value.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            provider
                .Setup(value => value.GetCapabilitiesAsync(
                    nodeId,
                    It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<HistorianNodeCapabilities>(
                    HistorianNodeCapabilities.ReadOnly));
            provider.As<IHistorianAtTimeProvider>()
                .Setup(value => value.ReadAtTimeAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianAtTimeReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<ArrayOf<DataValue>>(
                    []));
            var details = new ReadAtTimeDetails
            {
                ReqTimes =
                [
                    HarnessFixture.BaseTime,
                    HarnessFixture.BaseTime.AddSeconds(1)
                ],
                UseSimpleBounds = false
            };
            var nodeToRead = new HistoryReadValueId
            {
                NodeId = nodeId
            };
            var result = new HistoryReadResult();

            ServiceResult error =
                await HistorianDispatcher.DispatchAtTimeReadAsync(
                    h.SystemContext,
                    provider.Object,
                    node,
                    nodeToRead,
                    details,
                    TimestampsToReturn.Source,
                    result,
                    CancellationToken.None).ConfigureAwait(false);

            Assert.That(
                error.StatusCode,
                Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(
                result.StatusCode,
                Is.EqualTo(StatusCodes.BadUnexpectedError));
        }

        /// <summary>
        /// Verifies that releasing an empty continuation returns BadContinuationPointInvalid.
        /// </summary>
        [Test]
        public async Task ReleaseContinuationPointWithEmptyContinuationReturnsBadContinuationPointInvalidAsync()
        {
            HarnessFixture h = CreateHarness();
            var nodeToRead = new HistoryReadValueId
            {
                ContinuationPoint = ByteString.Empty
            };

            ServiceResult error = await HistorianDispatcher.ReleaseContinuationPointAsync(
                h.SystemContext, nodeToRead).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
        }

        /// <summary>
        /// Verifies that releasing an unknown continuation returns BadContinuationPointInvalid.
        /// </summary>
        [Test]
        public async Task ReleaseContinuationPointWithUnknownContinuationReturnsBadContinuationPointInvalidAsync()
        {
            HarnessFixture h = CreateHarness();
            var randomCp = new ByteString(Guid.NewGuid().ToByteArray());
            var nodeToRead = new HistoryReadValueId
            {
                ContinuationPoint = randomCp
            };

            ServiceResult error = await HistorianDispatcher.ReleaseContinuationPointAsync(
                h.SystemContext, nodeToRead).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
        }

        private static BaseDataVariableState CreateVariable(NodeId nodeId)
        {
            return new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("TestVar"),
                AccessLevel = AccessLevels.HistoryReadOrWrite,
                Historizing = true
            };
        }

        private static HarnessFixture CreateHarness()
        {
            return new HarnessFixture();
        }

        private static HarnessFixture CreateHarnessWithAggregateManager()
        {
            return new HarnessFixture(withAggregateManager: true);
        }

        private sealed class HarnessFixture
        {
            public static readonly DateTime BaseTime = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            public HarnessFixture(bool withAggregateManager = false)
            {
                Provider = new InMemoryHistorianProvider(
                    new InMemoryHistorianOptions(),
                    new FakeTimeProvider(BaseTime));

                var mockTelemetry = new Mock<ITelemetryContext>();

                var mockSession = new Mock<ISession>();

                // The real holder, not a stand-in dictionary: the dispatcher then meets the
                // same eviction and disposal rules a live session applies.
                var continuationPoints = new SessionContinuationPoints(
                    () => NodeId.Null, maxBrowse: 10, maxHistory: 10, store: null);
                mockSession.Setup(s => s.ContinuationPoints).Returns(continuationPoints);

                MockServer = new Mock<IServerInternal>();
                MockServer.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
                MockServer.Setup(s => s.ServerUris).Returns(new StringTable());
                MockServer.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));
                MockServer.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
                MockServer.Setup(s => s.Telemetry).Returns(mockTelemetry.Object);

                if (withAggregateManager)
                {
                    var capabilities =
                        new Mock<IServerCapabilitiesRegistry>();
                    var serverNodeManager =
                        new Mock<IServerNodeManager>();
                    serverNodeManager
                        .Setup(s => s.Capabilities)
                        .Returns(capabilities.Object);
                    MockServer
                        .Setup(s => s.ServerNodeManager)
                        .Returns(serverNodeManager.Object);
                    MockServer
                        .Setup(s => s.Capabilities)
                        .Returns(capabilities.Object);
                    AggregateManager = new AggregateManager(MockServer.Object);
                    MockServer
                        .Setup(s => s.AggregateManager)
                        .Returns(AggregateManager);
                }

                var opContext = new OperationContext(
                    new RequestHeader(),
                    null!,
                    RequestType.HistoryRead,
                    RequestLifetime.None,
                    mockSession.Object);
                SystemContext = new ServerSystemContext(MockServer.Object, opContext);
            }

            public InMemoryHistorianProvider Provider { get; }
            public ServerSystemContext SystemContext { get; }
            public Mock<IServerInternal> MockServer { get; }
            public AggregateManager? AggregateManager { get; }

            public ValueTask RegisterAggregateAsync(NodeId aggregateId)
            {
                if (AggregateManager == null)
                {
                    throw new InvalidOperationException(
                        "The harness does not have an aggregate manager.");
                }
                return AggregateManager.RegisterFactoryAsync(
                    aggregateId,
                    aggregateId.ToString(),
                    static (_, _, _, _, _, _, _) => null);
            }

            public NodeId SeedSamples(int count)
            {
                var nodeId = new NodeId($"branch-{Guid.NewGuid():N}", 1);
                Provider.Register(nodeId);

                var values = new List<DataValue>(count);
                for (int i = 0; i < count; i++)
                {
                    values.Add(new DataValue(
                        new Variant(i),
                        StatusCodes.Good,
                        sourceTimestamp: BaseTime.AddSeconds(i),
                        serverTimestamp: BaseTime.AddSeconds(i)));
                }
                HistorianOperationContext context = CreateContext(SystemContext);
                _ = Provider.InsertAsync(context, nodeId, values, CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
                return nodeId;
            }

            public static HistorianOperationContext CreateContext(ServerSystemContext systemContext)
            {
                return new HistorianOperationContext(
                    systemContext,
                    systemContext.OperationContext!,
                    null,
                    HistoryUpdateType.Insert);
            }
        }
    }
}
