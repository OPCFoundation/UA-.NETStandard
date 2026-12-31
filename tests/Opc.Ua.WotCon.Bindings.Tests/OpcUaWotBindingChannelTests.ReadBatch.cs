// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.WotCon.Bindings.OpcUa;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        /// <summary>
        /// Verifies independent Read outcomes at their request positions on one authenticated channel.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("CTT-WOTB-PROTOCOL-018")]
        public async Task SignedNativeReadBatchPreservesMixedResultsAtRequestPositionsAsync(bool rotate)
        {
            ArrayOf<ReadValueId> items = CreateReadBatch(rotate);
            StatusCode[] statuses = [StatusCodes.Good, StatusCodes.UncertainLastUsableValue, StatusCodes.BadOutOfRange];
            ArrayOf<string> table = ["Product", "Manufacturer", "Version"];
            DateTimeUtc source = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            DateTimeUtc server = new DateTime(2026, 12, 1, 0, 0, 1, DateTimeKind.Utc);
            DataValue[] native = Enumerable.Range(0, items.Count).Select(i =>
                new DataValue(Variant.From(table[i]), statuses[i], i == 1 ? DateTimeUtc.MinValue : source,
                    server, i == 1 ? (ushort)0 : (ushort)15, (ushort)(27 + i))).ToArray();

            OpcUaWotBindingChannel.NativeReadOutcome batch = await ReadSignedBatchAsync(items, response =>
            {
                response.Results = rotate ? [native[2], native[0], native[1]] : native;
                response.ResponseHeader.StringTable = table;
                response.DiagnosticInfos =
                [
                    new DiagnosticInfo { SymbolicId = rotate ? 2 : 0 },
                    new DiagnosticInfo { SymbolicId = rotate ? 0 : 1 },
                    new DiagnosticInfo { SymbolicId = rotate ? 1 : 2 }
                ];
                return null;
            }).ConfigureAwait(false);

            Assert.That(batch.RequestFailure, Is.Null);
            Assert.That(batch.OperationResults.Count, Is.EqualTo(items.Count));
            for (int position = 0; position < items.Count; position++)
            {
                int index = rotate ? (position + 2) % items.Count : position;
                WotReadResult item = batch.OperationResults[position];
                Assert.That(item.Status, Is.EqualTo(statuses[index]));
                Assert.That(item.RequestFailure, Is.Null);
                Assert.That(item.OperationResult?.StatusCode, Is.EqualTo(statuses[index]));
                Assert.That(item.OperationResult?.SymbolicId, Is.EqualTo(table[index]));
                Assert.That(item.RawValue, Is.EqualTo(native[index]));
                DataValue usable = index == 2 ? native[index].WithWrappedValue(Variant.Null) : native[index];
                Assert.That(item.Value, Is.EqualTo(usable));
            }
        }

        /// <summary>
        /// Verifies that a signed server ServiceFault yields no synthetic operation entries.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-018")]
        public async Task SignedNativeReadBatchServiceFaultHasNoOperationResultsAsync()
        {
            ArrayOf<string> table = ["urn:batch:request", "BatchRejected", "en", "Read rejected", "Request", "Limit"];
            var diagnostic = new DiagnosticInfo
            {
                NamespaceUri = 0,
                SymbolicId = 1,
                Locale = 2,
                LocalizedText = 3,
                InnerStatusCode = StatusCodes.BadTypeMismatch,
                InnerDiagnosticInfo = new DiagnosticInfo { SymbolicId = 4, Locale = 2, LocalizedText = 5 }
            };
            OpcUaWotBindingChannel.NativeReadOutcome batch = await ReadSignedBatchAsync(CreateReadBatch(false),
                _ => new ServiceResult(StatusCodes.BadTooManyOperations, diagnostic, table)).ConfigureAwait(false);

            Assert.That(batch.OperationResults.IsEmpty, Is.True);
            Assert.That(batch.RequestFailure?.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            Assert.That(batch.RequestFailure?.NamespaceUri, Is.EqualTo(table[0]));
            Assert.That(batch.RequestFailure?.SymbolicId, Is.EqualTo(table[1]));
            Assert.That(batch.RequestFailure?.LocalizedText, Is.EqualTo(new LocalizedText(table[2], table[3])));
            Assert.That(batch.RequestFailure?.InnerResult?.StatusCode, Is.EqualTo(StatusCodes.BadTypeMismatch));
            Assert.That(batch.RequestFailure?.InnerResult?.SymbolicId, Is.EqualTo(table[4]));
            Assert.That(batch.RequestFailure?.InnerResult?.LocalizedText,
                Is.EqualTo(new LocalizedText(table[2], table[5])));
        }

        /// <summary>
        /// Verifies that an invalid batch is not dispatched or split by the Session.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task NativeReadRejectsEmptyOrOversizedBatchWithoutDispatchAsync(bool empty)
        {
            var session = new Mock<ISession>(MockBehavior.Strict);
            session.SetupGet(s => s.OperationLimits).Returns(new OperationLimits { MaxNodesPerRead = 2 });
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await OpcUaWotBindingChannel.ReadNativeAsync(
                    session.Object, empty ? [] : CreateReadBatch(false), DiagnosticsMasks.None,
                    m_session.MessageContext, default).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(error?.StatusCode, Is.EqualTo(
                empty ? StatusCodes.BadNothingToDo : StatusCodes.BadTooManyOperations));
            session.Verify(s => s.ReadAsync(It.IsAny<RequestHeader>(), It.IsAny<double>(),
                It.IsAny<TimestampsToReturn>(), It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        private static async Task<OpcUaWotBindingChannel.NativeReadOutcome> ReadSignedBatchAsync(
            ArrayOf<ReadValueId> items, Func<ReadResponse, ServiceResult?> inject)
        {
            const DiagnosticsMasks mask = DiagnosticsMasks.OperationAll | DiagnosticsMasks.ServiceAll;
            var receipts = new ConcurrentQueue<(NodeId[] Nodes, bool ValueReads, bool Authenticated, string ChannelId,
                StatusCode Status, StatusCode[] ItemStatuses)>();
            OpcUaWotBindingChannel.NativeReadOutcome result = default;
            await WithSignedReadPeerAsync(async (session, server) =>
            {
                server.InjectReadResponse = (channel, header, received, response) =>
                {
                    if ((header.ReturnDiagnostics & (uint)mask) != (uint)mask)
                    {
                        return null;
                    }
                    ReadValueId[] observed = received.Span.ToArray();
                    receipts.Enqueue((observed.Select(item => item.NodeId).ToArray(),
                        observed.All(item => item.AttributeId == Attributes.Value),
                        IsAuthenticatedSignedRead(channel, header),
                        channel.SecureChannelId, response.ResponseHeader.ServiceResult,
                        response.Results.Span.ToArray().Select(value => value.StatusCode).ToArray()));
                    return received.Count == items.Count ? inject(response) : null;
                };
                try
                {
                    result = await OpcUaWotBindingChannel.ReadNativeAsync(
                        session, items, mask, session.MessageContext, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    server.InjectReadResponse = null;
                }
            }).ConfigureAwait(false);

            Assert.That(receipts, Has.Count.EqualTo(1));
            Assert.That(receipts.TryDequeue(out var receipt), Is.True);
            Assert.That(receipt.Authenticated, Is.True);
            Assert.That(receipt.ChannelId, Is.Not.Empty);
            Assert.That(receipt.ValueReads, Is.True);
            Assert.That(receipt.Nodes, Is.EqualTo(items.Span.ToArray().Select(item => item.NodeId)));
            Assert.That(receipt.Status, Is.EqualTo(StatusCodes.Good));
            Assert.That(receipt.ItemStatuses, Has.Length.EqualTo(items.Count));
            Assert.That(receipt.ItemStatuses, Is.All.EqualTo(StatusCodes.Good));
            return result;
        }

        private static ArrayOf<ReadValueId> CreateReadBatch(bool rotate)
        {
            var product = new ReadValueId
            {
                NodeId = Ua.VariableIds.Server_ServerStatus_BuildInfo_ProductName,
                AttributeId = Attributes.Value
            };
            var manufacturer = new ReadValueId
            {
                NodeId = Ua.VariableIds.Server_ServerStatus_BuildInfo_ManufacturerName,
                AttributeId = Attributes.Value
            };
            var version = new ReadValueId
            {
                NodeId = Ua.VariableIds.Server_ServerStatus_BuildInfo_SoftwareVersion,
                AttributeId = Attributes.Value
            };
            return rotate ? [version, product, manufacturer] : [product, manufacturer, version];
        }
    }
}
