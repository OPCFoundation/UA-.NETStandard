// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    [TestFixture]
    [Category("MigrationShim")]
    [Parallelizable]
    public class ClientShimTests
    {
        [Test]
        public void SyncReadForwardsToAsyncRead()
        {
            var results = new ArrayOf<DataValue>(new[] { new DataValue(new Variant(3)) });
            var responseHeader = new ResponseHeader { RequestHandle = 9 };
            var client = new Mock<IAttributeServiceSetClientMethods>(MockBehavior.Strict);
            client
                .Setup(c => c.ReadAsync(
                    It.IsAny<RequestHeader>(),
                    0,
                    TimestampsToReturn.Both,
                    It.IsAny<ArrayOf<ReadValueId>>(),
                    CancellationToken.None))
                .Returns(new ValueTask<ReadResponse>(new ReadResponse
                {
                    ResponseHeader = responseHeader,
                    Results = results
                }));

            ResponseHeader header = client.Object.Read(
                null,
                0,
                TimestampsToReturn.Both,
                new ArrayOf<ReadValueId>(new[] { new ReadValueId { NodeId = new NodeId(1u) } }),
                out ArrayOf<DataValue> values,
                out ArrayOf<DiagnosticInfo> _);

            Assert.That(header, Is.SameAs(responseHeader));
            Assert.That(values.Count, Is.EqualTo(1));
            Assert.That(values[0].WrappedValue, Is.EqualTo(new Variant(3)));
        }

        [Test]
        public void SyncCallPropagatesServiceFault()
        {
            var client = new Mock<IMethodServiceSetClientMethods>(MockBehavior.Strict);
            client
                .Setup(c => c.CallAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<ArrayOf<CallMethodRequest>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<CallResponse>(
                    Task.FromException<CallResponse>(
                        new ServiceResultException(StatusCodes.BadTimeout))));

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => client.Object.Call(
                    null,
                    default,
                    out ArrayOf<CallMethodResult> _,
                    out ArrayOf<DiagnosticInfo> _));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadTimeout));
        }
    }
}
