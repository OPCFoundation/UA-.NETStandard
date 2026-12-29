// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies the pooled storage of a Read: the arrays the node managers fill, and the
    /// response that returns its values to the pool once the transport has encoded it.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Parallelizable(ParallelScope.All)]
    public sealed class ReadResultBufferTests
    {
        /// <summary>
        /// The values of a Read response are encoded before the transport reuses the
        /// response; returning the buffer then clears it, and what later requests write
        /// into the same arrays does not change the encoded response.
        /// </summary>
        [Test]
        public void ValuesSurviveEncodingAfterTheBufferWasReturned()
        {
            // not retained, so no other test can rent it while it is inspected.
            ReadResultBuffer buffer = ReadResultBuffer.CreateUnpooled(3);
            DataValue[] values = buffer.Values;
            buffer.Values[0] = new DataValue(new Variant(42));
            buffer.Values[1] = new DataValue(new Variant("text"));
            buffer.Values[2] = DataValue.FromStatusCode(StatusCodes.BadNodeIdUnknown, DateTime.UtcNow);
            var response = new PooledReadResponse(buffer);

            byte[] encoded = Encode(response);
            ((IPooledEncodeable)response).Reuse();

            Assert.Multiple(() =>
            {
                Assert.That(buffer.Count, Is.Zero, "returned");
                Assert.That(values.Take(3).All(value => value.IsNull), Is.True, "cleared on return");
                Assert.That(response.Results.Count, Is.Zero, "a reused response shows no results");
            });

            // a later request fills the same arrays.
            values[0] = new DataValue(new Variant(-1));
            values[1] = new DataValue(new Variant("other"));

            ReadResponse decoded = Decode(encoded);
            Assert.Multiple(() =>
            {
                Assert.That(decoded.Results.Count, Is.EqualTo(3));
                Assert.That(decoded.Results[0].WrappedValue.GetInt32(), Is.EqualTo(42));
                Assert.That(decoded.Results[1].WrappedValue.GetString(), Is.EqualTo("text"));
                Assert.That(decoded.Results[2].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            });
        }

        /// <summary>
        /// A response reused twice returns its buffer once.
        /// </summary>
        [Test]
        public void ReuseReturnsTheBufferOnce()
        {
            ReadResultBuffer buffer = ReadResultBuffer.Rent(2);
            var response = new PooledReadResponse(buffer);

            ((IPooledEncodeable)response).Reuse();
            ReadResultBuffer next = ReadResultBuffer.Rent(2);
            next.Values[0] = new DataValue(new Variant(7));

            // a second reuse must not return the buffer another request may have rented.
            ((IPooledEncodeable)response).Reuse();

            Assert.Multiple(() =>
            {
                Assert.That(next.Count, Is.EqualTo(2));
                Assert.That(next.Values[0].WrappedValue.GetInt32(), Is.EqualTo(7));
            });
            next.Return();
        }

        /// <summary>
        /// A clone of a pooled response owns no buffer and keeps its values after the
        /// original was reused.
        /// </summary>
        [Test]
        public void CloneKeepsItsValuesAfterTheOriginalWasReused()
        {
            ReadResultBuffer buffer = ReadResultBuffer.CreateUnpooled(2);
            buffer.Values[0] = new DataValue(new Variant(1));
            buffer.Values[1] = new DataValue(new Variant(2));
            var response = new PooledReadResponse(buffer);

            var clone = (ReadResponse)response.Clone();
            ((IPooledEncodeable)response).Reuse();
            ((IPooledEncodeable)clone).Reuse();

            Assert.Multiple(() =>
            {
                Assert.That(clone.Results.Count, Is.EqualTo(2));
                Assert.That(clone.Results[0].WrappedValue.GetInt32(), Is.EqualTo(1));
                Assert.That(clone.Results[1].WrappedValue.GetInt32(), Is.EqualTo(2));
            });
        }

        /// <summary>
        /// A copy made through the generated, non-virtual
        /// <see cref="ReadResponse.MemberwiseClone"/> does not own the buffer: reusing
        /// it leaves the original's values intact, and the original returns the buffer
        /// once. The copy keeps its own values after the original was reused.
        /// </summary>
        [Test]
        public void MemberwiseCopyDoesNotOwnTheBuffer()
        {
            ReadResultBuffer buffer = ReadResultBuffer.CreateUnpooled(2);
            DataValue[] values = buffer.Values;
            buffer.Values[0] = new DataValue(new Variant(11));
            buffer.Values[1] = new DataValue(new Variant("twelve"));
            ReadResponse response = new PooledReadResponse(buffer);

            var copy = (ReadResponse)response.MemberwiseClone();
            ((IPooledEncodeable)copy).Reuse();

            Assert.Multiple(() =>
            {
                Assert.That(buffer.Count, Is.EqualTo(2), "a copy does not return the buffer");
                Assert.That(values[0].WrappedValue.GetInt32(), Is.EqualTo(11), "not cleared");
                Assert.That(response.Results.Count, Is.EqualTo(2));
            });

            ReadResponse decoded = Decode(Encode(response));
            ((IPooledEncodeable)response).Reuse();
            ((IPooledEncodeable)copy).Reuse();
            values[0] = new DataValue(new Variant(-1));

            Assert.Multiple(() =>
            {
                Assert.That(decoded.Results[0].WrappedValue.GetInt32(), Is.EqualTo(11));
                Assert.That(decoded.Results[1].WrappedValue.GetString(), Is.EqualTo("twelve"));
                Assert.That(buffer.Count, Is.Zero, "the original returned the buffer");
                Assert.That(copy.Results.Count, Is.EqualTo(2));
                Assert.That(copy.Results[0].WrappedValue.GetInt32(), Is.EqualTo(11), "the copy keeps its values");
            });
        }

        /// <summary>
        /// The pooled arrays are larger than the request, while the response results have
        /// exactly the request's length.
        /// </summary>
        [Test]
        public void ResultsHaveTheRequestLength()
        {
            ReadResultBuffer buffer = ReadResultBuffer.Rent(3);
            try
            {
                buffer.Values[2] = new DataValue(new Variant(5));

                Assert.Multiple(() =>
                {
                    Assert.That(buffer.Values, Has.Length.GreaterThan(3), "pooled capacity");
                    Assert.That(buffer.Errors, Has.Length.EqualTo(buffer.Values.Length));
                    Assert.That(buffer.Handles, Has.Length.EqualTo(buffer.Values.Length));
                    Assert.That(buffer.Results.Count, Is.EqualTo(3));
                    Assert.That(buffer.Results[2].WrappedValue.GetInt32(), Is.EqualTo(5));
                });
            }
            finally
            {
                buffer.Return();
            }
        }

        /// <summary>
        /// The operation results and the attribute cache are cleared once the dispatch is
        /// done, while the values stay for the response.
        /// </summary>
        [Test]
        public void ReleaseDispatchStateKeepsTheValues()
        {
            ReadResultBuffer buffer = ReadResultBuffer.CreateUnpooled(2);
            buffer.Values[0] = new DataValue(new Variant(3));
            buffer.Errors[0] = new ServiceResult(StatusCodes.BadNotReadable);
            buffer.AttributeCache[new NodeId(1)] = [new Variant(1)];

            buffer.ReleaseDispatchState();

            Assert.Multiple(() =>
            {
                Assert.That(buffer.Errors[0], Is.Null);
                Assert.That(buffer.AttributeCache, Is.Empty);
                Assert.That(buffer.Values[0].WrappedValue.GetInt32(), Is.EqualTo(3));
            });
        }

        /// <summary>
        /// A request larger than the largest pooled capacity gets a buffer of its exact
        /// size, which is not retained.
        /// </summary>
        [Test]
        public void OversizedRequestGetsAnExactBuffer()
        {
            int count = ReadResultBuffer.MaxPooledCapacity + 1;
            ReadResultBuffer buffer = ReadResultBuffer.Rent(count);
            buffer.Values[count - 1] = new DataValue(new Variant(9));
            DataValue[] values = buffer.Values;

            Assert.That(values, Has.Length.EqualTo(count));
            Assert.That(buffer.Results.Count, Is.EqualTo(count));

            buffer.Return();
            Assert.That(values[count - 1].IsNull, Is.True);
            Assert.That(() => ReadResultBuffer.Rent(0), Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        /// <summary>
        /// A buffer hands out the same response, with the same header, each time it is
        /// rented; a header mutated by the previous request is reset to the default.
        /// </summary>
        [Test]
        public void RentResponseReusesTheResponseAndResetsItsHeader()
        {
            // not retained, so no other test can rent it while it is inspected.
            ReadResultBuffer buffer = ReadResultBuffer.CreateUnpooled(1);
            buffer.Values[0] = new DataValue(new Variant(1));
            PooledReadResponse first = buffer.RentResponse(default);
            ResponseHeader header = first.ResponseHeader;
            header.RequestHandle = 7;
            header.ServiceResult = StatusCodes.BadTimeout;
            header.StringTable = ["text"];
            header.AdditionalHeader = new ExtensionObject(new AdditionalParametersType());
            Assert.That(first.Results[0].WrappedValue.GetInt32(), Is.EqualTo(1));

            ((IPooledEncodeable)first).Reuse();
            Assert.That(first.Results.Count, Is.Zero, "a reused response shows no results");

            // the transport reused the response; the next request of the buffer takes it.
            PooledReadResponse second = buffer.RentResponse(default);

            Assert.Multiple(() =>
            {
                Assert.That(second, Is.SameAs(first));
                Assert.That(second.ResponseHeader, Is.SameAs(header));
                Assert.That(second.ResponseHeader.IsEqual(new ResponseHeader()), Is.True, "reset");
            });
        }

        /// <summary>
        /// Resetting a header that had every field set yields a header equal to a newly
        /// constructed one.
        /// </summary>
        [Test]
        public void ResetHeaderRestoresTheDefaults()
        {
            var header = new ResponseHeader
            {
                Timestamp = DateTime.UtcNow,
                RequestHandle = 3,
                ServiceResult = StatusCodes.BadInternalError,
                ServiceDiagnostics = new DiagnosticInfo { SymbolicId = 1 },
                StringTable = ["a", "b"],
                AdditionalHeader = new ExtensionObject(new AdditionalParametersType())
            };

            PooledReadResponse.ResetHeader(header);

            Assert.That(header.IsEqual(new ResponseHeader()), Is.True);
            Assert.That(
                Encode(new ReadResponse { ResponseHeader = header }),
                Is.EqualTo(Encode(new ReadResponse())));
        }

        /// <summary>
        /// A buffer returned without its response being reused (the service failed after
        /// the response was rented) takes the buffer back from the response.
        /// </summary>
        [Test]
        public void ReturnTakesTheBufferBackFromTheResponse()
        {
            ReadResultBuffer buffer = ReadResultBuffer.CreateUnpooled(1);
            buffer.Values[0] = new DataValue(new Variant(5));
            PooledReadResponse response = buffer.RentResponse(default);

            buffer.Return();
            Assert.That(response.Results.Count, Is.Zero);

            // a late reuse of the response owns no buffer, so it does not return it again.
            buffer.Values[0] = new DataValue(new Variant(6));
            ((IPooledEncodeable)response).Reuse();
            Assert.That(buffer.Values[0].WrappedValue.GetInt32(), Is.EqualTo(6));
        }

        /// <summary>
        /// A reused response keeps nothing of its last request's header while it is idle,
        /// and drops a header that replaced its own.
        /// </summary>
        [Test]
        public void ReuseReleasesTheHeaderOfTheLastRequest()
        {
            ReadResultBuffer buffer = ReadResultBuffer.CreateUnpooled(1);
            PooledReadResponse response = buffer.RentResponse(default);
            ResponseHeader own = response.ResponseHeader;
            own.ServiceDiagnostics = new DiagnosticInfo { SymbolicId = 1 };
            own.StringTable = ["diagnostics"];
            own.AdditionalHeader = new ExtensionObject(new Argument { Name = "extra" });

            // a server that replaced the header instead of filling the one it was given.
            response.ResponseHeader = new ResponseHeader { RequestHandle = 9 };
            ((IPooledEncodeable)response).Reuse();

            Assert.Multiple(() =>
            {
                Assert.That(response.ResponseHeader, Is.SameAs(own));
                Assert.That(own.IsEqual(new ResponseHeader()), Is.True);
            });
        }

        private static byte[] Encode(ReadResponse response)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using var encoder = new BinaryEncoder(context);
            response.Encode(encoder);
            return encoder.CloseAndReturnBuffer()!;
        }

        private static ReadResponse Decode(byte[] encoded)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using var decoder = new BinaryDecoder(encoded, context);
            var decoded = new ReadResponse();
            decoded.Decode(decoder);
            return decoded;
        }
    }
}
