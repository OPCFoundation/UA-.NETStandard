// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    /// <summary>
    /// Native Session prerequisites for the Write portion of CTT-WOTB-PROTOCOL-018.
    /// These tests do not admit or dispatch a WoT batch.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    [Category("WoTNativeWriteResponse")]
    public sealed class OpcUaNativeWriteResponseTests
    {
        /// <summary>
        /// Sends both orders on one Session and resolves the failed item using its own response.
        /// </summary>
        [Test]
        public async Task ReversedWritesKeepStatusesAndDiagnosticsAtTheirRequestPositionsAsync()
        {
            await using var session = SessionMock.Create();
            ArrayOf<WriteValue> forward = [Write("Speed", 120), Write("Pressure", 42)];
            ArrayOf<WriteValue> reverse = [forward[1], forward[0]];
            session.Channel.Setup(channel => channel.SendRequestAsync(
                    It.Is<IServiceRequest>(request => Matches(request, forward)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Response(false));
            session.Channel.Setup(channel => channel.SendRequestAsync(
                    It.Is<IServiceRequest>(request => Matches(request, reverse)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Response(true));

            var diagnostics = new RequestHeader { ReturnDiagnostics = (uint)DiagnosticsMasks.OperationAll };
            WriteResponse first = await session.WriteAsync(diagnostics, forward, CancellationToken.None)
                .ConfigureAwait(false);
            WriteResponse second = await session.WriteAsync(diagnostics, reverse, CancellationToken.None)
                .ConfigureAwait(false);
            ServiceResult speedFirst = ResolveItem(first, forward, 0);
            ServiceResult pressureFirst = ResolveItem(first, forward, 1);
            ServiceResult pressureSecond = ResolveItem(second, reverse, 0);
            ServiceResult speedSecond = ResolveItem(second, reverse, 1);

            Assert.That(speedFirst.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(speedSecond.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(pressureFirst.StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
            Assert.That(pressureSecond.StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
            Assert.That(pressureFirst.SymbolicId, Is.EqualTo("PressureForward"));
            Assert.That(pressureSecond.SymbolicId, Is.EqualTo("PressureReverse"));
            Assert.That(pressureFirst.LocalizedText.Text, Is.EqualTo("Pressure rejected in forward response"));
            Assert.That(pressureSecond.LocalizedText.Text, Is.EqualTo("Pressure rejected in reversed response"));
            Assert.That(pressureFirst.AdditionalInfo, Is.EqualTo("1"));
            Assert.That(pressureSecond.AdditionalInfo, Is.EqualTo("1"));
            session.Channel.Verify(channel => channel.SendRequestAsync(
                It.Is<IServiceRequest>(request => Matches(request, forward)),
                It.IsAny<CancellationToken>()), Times.Once);
            session.Channel.Verify(channel => channel.SendRequestAsync(
                It.Is<IServiceRequest>(request => Matches(request, reverse)),
                It.IsAny<CancellationToken>()), Times.Once);
            session.Channel.Verify(channel => channel.SendRequestAsync(
                It.Is<IServiceRequest>(request => request is WriteRequest),
                It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        /// <summary>
        /// A Bad Write header with no result list surfaces as a request failure, not a successful response.
        /// </summary>
        [Test]
        public async Task BadWriteHeaderDoesNotReturnAnOperationResponseAsync()
        {
            await using var session = SessionMock.Create();
            ArrayOf<WriteValue> writes = [Write("Speed", 120), Write("Pressure", 42)];
            session.Channel.Setup(channel => channel.SendRequestAsync(
                    It.Is<IServiceRequest>(request => Matches(request, writes)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WriteResponse
                {
                    ResponseHeader = new ResponseHeader
                    {
                        ServiceResult = StatusCodes.BadTooManyOperations,
                        ServiceDiagnostics = new DiagnosticInfo { LocalizedText = 0 },
                        StringTable = ["Write request refused"]
                    }
                });
            WriteResponse? response = null;
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                response = await session.WriteAsync(null, writes, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);

            Assert.That(response, Is.Null);
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            Assert.That(error.Result.LocalizedText.Text, Is.EqualTo("Write request refused"));
            session.Channel.Verify(channel => channel.SendRequestAsync(
                It.Is<IServiceRequest>(request => request is WriteRequest), It.IsAny<CancellationToken>()), Times.Once);
        }

        private static bool Matches(IServiceRequest request, ArrayOf<WriteValue> expected)
        {
            if (request is not WriteRequest write || write.NodesToWrite.Count != expected.Count)
            {
                return false;
            }
            for (int i = 0; i < expected.Count; i++)
            {
                WriteValue actual = write.NodesToWrite[i];
                if (actual.NodeId != expected[i].NodeId ||
                    actual.AttributeId != Attributes.Value ||
                    !actual.Value.WrappedValue.Equals(expected[i].Value.WrappedValue))
                {
                    return false;
                }
            }
            return true;
        }

        private static WriteValue Write(string name, int value)
        {
            return new WriteValue
            {
                NodeId = new NodeId(name, 2),
                AttributeId = Attributes.Value,
                Value = new DataValue(new Variant(value))
            };
        }

        private static WriteResponse Response(bool reversed)
        {
            var diagnostic = new DiagnosticInfo { SymbolicId = 0, LocalizedText = 1, AdditionalInfo = "1" };
            return new WriteResponse
            {
                ResponseHeader = new ResponseHeader
                {
                    StringTable = reversed
                        ? ["PressureReverse", "Pressure rejected in reversed response"]
                        : ["PressureForward", "Pressure rejected in forward response"]
                },
                Results = reversed
                    ? [StatusCodes.BadNotWritable, StatusCodes.Good]
                    : [StatusCodes.Good, StatusCodes.BadNotWritable],
                DiagnosticInfos = reversed ? [diagnostic, null!] : [null!, diagnostic]
            };
        }

        private static ServiceResult ResolveItem(WriteResponse response, ArrayOf<WriteValue> request, int index)
        {
            ClientBase.ValidateResponse(response.Results, request);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, request);
            return ClientBase.GetResult(
                response.Results[index], index, response.DiagnosticInfos, response.ResponseHeader);
        }
    }
}
