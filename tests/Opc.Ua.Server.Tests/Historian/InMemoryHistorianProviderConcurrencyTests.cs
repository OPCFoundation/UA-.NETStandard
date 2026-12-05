// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2007: tests run without a SynchronizationContext; ConfigureAwait(false)
// adds noise without a behavioural benefit. Disabled file-level for the suite.
#pragma warning disable CA2007

using System;
using System.Collections.Generic;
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
    /// Verifies the per-node locking of the in-memory historian: concurrent operations on
    /// different nodes keep every value, and a node removed while it is written is
    /// recreated instead of losing the write to the removed archive.
    /// </summary>
    [TestFixture]
    [Category("Historian")]
    [Parallelizable(ParallelScope.All)]
    public class InMemoryHistorianProviderConcurrencyTests
    {
        private const ushort NamespaceIndex = 1;
        private const int NodeCount = 4;
        private const int ValuesPerNode = 400;

        /// <summary>
        /// Concurrent single-value inserts, bulk inserts and paged reads of different nodes
        /// keep every value and page through each node completely.
        /// </summary>
        [Test]
        public async Task ConcurrentWritesAndPagedReadsOfDifferentNodesKeepEveryValueAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            HistorianOperationContext context = CreateContext();
            var nodes = new NodeId[NodeCount];
            for (int n = 0; n < NodeCount; n++)
            {
                nodes[n] = new NodeId("node" + n, NamespaceIndex);
                provider.Register(nodes[n]);
            }

            using var stop = new CancellationTokenSource();
            var writers = new List<Task>();
            var readers = new List<Task>();
            for (int n = 0; n < NodeCount; n++)
            {
                NodeId nodeId = nodes[n];
                bool bulk = n % 2 == 0;
                writers.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < ValuesPerNode; i++)
                    {
                        DataValue value = MakeValue(BaseTime.AddSeconds(i), i);
                        StatusCode status;
                        if (bulk)
                        {
                            ArrayOf<HistorianUpdateOutcome<DataValue>> outcome = await provider.InsertBatchAsync(
                                context,
                                new[] { new HistorianDataBatch(nodeId, new[] { value }) },
                                CancellationToken.None);
                            status = outcome[0].OperationResults[0];
                        }
                        else
                        {
                            HistorianUpdateOutcome<DataValue> outcome = await provider.InsertAsync(
                                context, nodeId, new[] { value }, CancellationToken.None);
                            status = outcome.OperationResults[0];
                        }
                        Assert.That(status, Is.EqualTo(StatusCodes.GoodEntryInserted));
                    }
                }));
                readers.Add(Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        int count = await CountValuesAsync(provider, context, nodeId, 50);
                        Assert.That(count, Is.InRange(0, ValuesPerNode));
                    }
                }));
            }

            try
            {
                await Task.WhenAll(writers);
            }
            finally
            {
                // stop and join the readers even when a writer failed.
                stop.Cancel();
                await Task.WhenAll(readers);
            }

            foreach (NodeId nodeId in nodes)
            {
                Assert.That(
                    await CountValuesAsync(provider, context, nodeId, 50),
                    Is.EqualTo(ValuesPerNode));
            }
        }

        /// <summary>
        /// A write racing <see cref="InMemoryHistorianProvider.Forget"/> lands in the
        /// archive the provider holds afterwards, never in the removed one: every value
        /// written after the last removal is read back.
        /// </summary>
        [Test]
        public async Task WritesRacingForgetLandInTheCurrentArchiveAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            HistorianOperationContext context = CreateContext();
            var nodeId = new NodeId("forgotten", NamespaceIndex);
            provider.Register(nodeId);

            using var stop = new CancellationTokenSource();
            Task forgetter = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    provider.Forget(nodeId);
                }
            });
            try
            {
                for (int i = 0; i < ValuesPerNode; i++)
                {
                    await provider.InsertAsync(
                        context,
                        nodeId,
                        new[] { MakeValue(BaseTime.AddSeconds(i), i) },
                        CancellationToken.None);
                }
            }
            finally
            {
                // stop and join the forgetter even when an insert failed.
                stop.Cancel();
                await forgetter;
            }

            // the forgetter stopped: from here on every write must be readable.
            for (int i = 0; i < 10; i++)
            {
                HistorianUpdateOutcome<DataValue> outcome = await provider.InsertAsync(
                    context,
                    nodeId,
                    new[] { MakeValue(BaseTime.AddSeconds(ValuesPerNode + i), i) },
                    CancellationToken.None);
                Assert.That(StatusCode.IsGood(outcome.OperationResults[0]), Is.True);
            }
            Assert.That(await provider.IsHistorizingAsync(nodeId, CancellationToken.None), Is.True);
            int count = await CountValuesAsync(provider, context, nodeId, 1000);
            Assert.That(count, Is.GreaterThanOrEqualTo(10));
        }

        /// <summary>
        /// Reads of a node that was forgotten return an empty page.
        /// </summary>
        [Test]
        public async Task ReadAfterForgetReturnsEmptyPageAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            HistorianOperationContext context = CreateContext();
            var nodeId = new NodeId("gone", NamespaceIndex);
            provider.Register(nodeId);
            await provider.InsertAsync(
                context, nodeId, new[] { MakeValue(BaseTime, 1) }, CancellationToken.None);

            Assert.That(provider.Forget(nodeId), Is.True);

            Assert.That(await CountValuesAsync(provider, context, nodeId, 10), Is.Zero);
            Assert.That(await provider.IsHistorizingAsync(nodeId, CancellationToken.None), Is.False);
        }

        /// <summary>
        /// The key selector is bound to the node's archive: registering a node as structured
        /// after its archive exists switches later writes to the structured keys, and a
        /// forgotten structured node comes back with the timestamp-only selector.
        /// </summary>
        [Test]
        public async Task KeySelectorFollowsTheArchiveAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            HistorianOperationContext context = CreateContext();
            var nodeId = new NodeId("rebound", NamespaceIndex);
            provider.Register(nodeId);
            provider.RegisterStructured(nodeId, KeyValuePairStructuredDataKeySelector.Instance);

            HistorianUpdateOutcome<DataValue> structured = await provider.InsertAsync(
                context,
                nodeId,
                new[] { MakePair("A", BaseTime, 1), MakePair("B", BaseTime, 2) },
                CancellationToken.None);
            Assert.That(structured.OperationResults[0], Is.EqualTo(StatusCodes.GoodEntryInserted));
            Assert.That(structured.OperationResults[1], Is.EqualTo(StatusCodes.GoodEntryInserted));

            Assert.That(provider.Forget(nodeId), Is.True);

            HistorianUpdateOutcome<DataValue> plain = await provider.InsertAsync(
                context,
                nodeId,
                new[] { MakePair("A", BaseTime, 1), MakePair("B", BaseTime, 2) },
                CancellationToken.None);
            Assert.That(plain.OperationResults[0], Is.EqualTo(StatusCodes.GoodEntryInserted));
            Assert.That(StatusCode.IsBad(plain.OperationResults[1]), Is.True);
            Assert.That(await CountValuesAsync(provider, context, nodeId, 10), Is.EqualTo(1));
        }

        private static DataValue MakePair(string name, DateTime sourceTimestamp, double reading)
        {
            var pair = new KeyValuePair
            {
                Key = new QualifiedName(name, NamespaceIndex),
                Value = new Variant(reading)
            };
            return new DataValue(
                new Variant(new ExtensionObject(pair)),
                StatusCodes.Good,
                sourceTimestamp: sourceTimestamp,
                serverTimestamp: sourceTimestamp);
        }

        private static async Task<int> CountValuesAsync(
            InMemoryHistorianProvider provider,
            HistorianOperationContext context,
            NodeId nodeId,
            uint pageSize)
        {
            var request = new HistorianRawReadRequest
            {
                NodeId = nodeId,
                StartTime = BaseTime,
                EndTime = BaseTime.AddDays(1),
                MaxValues = pageSize,
                IsForward = true
            };
            int count = 0;
            HistorianResumeToken token = default;
            while (true)
            {
                HistorianPage<HistoricalDataValue> page = await provider.ReadRawAsync(
                    context, request, token, CancellationToken.None);
                count += page.Values.Count;
                if (page.IsFinal)
                {
                    return count;
                }
                token = page.NextToken;
            }
        }

        private static readonly DateTime BaseTime = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static DataValue MakeValue(DateTime sourceTimestamp, double value)
        {
            return new DataValue(new Variant(value), StatusCodes.Good, sourceTimestamp: sourceTimestamp, serverTimestamp: sourceTimestamp);
        }

        private static HistorianOperationContext CreateContext()
        {
            var mockTelemetry = new Mock<ITelemetryContext>();
            var mockServer = new Mock<IServerInternal>();
            mockServer.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
            mockServer.Setup(s => s.ServerUris).Returns(new StringTable());
            mockServer.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));
            mockServer.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            mockServer.Setup(s => s.Telemetry).Returns(mockTelemetry.Object);

            var opContext = new OperationContext(
                new RequestHeader(), null, RequestType.HistoryUpdate, RequestLifetime.None);
            var systemContext = new ServerSystemContext(mockServer.Object, opContext);
            return new HistorianOperationContext(
                systemContext, opContext, null, HistoryUpdateType.Insert);
        }
    }
}
