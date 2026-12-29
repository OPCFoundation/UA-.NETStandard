// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Server
{
    /// <summary>
    /// Tests for <see cref="RequestHandleReader"/> and the ServiceFault it feeds
    /// (OPC 10000-4 §7.33: the requestHandle should be echoed even for a request
    /// that is not valid).
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class RequestHandleReaderTests
    {
        private const uint kRequestHandle = 4711;
        private const int kDecodeMaxStringLength = 100;

        private ITelemetryContext m_telemetry = null!;

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
        }

        /// <summary>
        /// A nested JSON response yields its handle only when the configured depth permits reading the header.
        /// </summary>
        [Test]
        public void ResponseHandleHonorsTheConfiguredJsonDepth()
        {
            string json = "{\"Results\":" +
                new string('[', 65) +
                "0" +
                new string(']', 65) +
                ",\"ResponseHeader\":{\"RequestHandle\":4711}}";
            byte[] message = Encoding.UTF8.GetBytes(json);
            ServiceMessageContext context = CreateContext(0);
            context.MaxEncodingNestingLevels = 64;
            Assert.That(RequestHandleReader.FromJsonResponse(message, context), Is.Zero);
            context.MaxEncodingNestingLevels = 200;
            Assert.That(RequestHandleReader.FromJsonResponse(message, context), Is.EqualTo(kRequestHandle));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FromBinaryReadsHandleOfRequestAboveMaxStringLength(bool stringAuthenticationToken)
        {
            ReadRequest request = CreateOversizedRequest(stringAuthenticationToken);
            byte[] message = BinaryEncoder.EncodeMessage(request, CreateContext(0));
            ServiceMessageContext decodeContext = CreateContext(kDecodeMaxStringLength);

            // the request itself cannot be decoded
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => BinaryDecoder.DecodeMessage<IServiceRequest>(message, decodeContext))!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));

            Assert.That(RequestHandleReader.FromBinary(message), Is.EqualTo(kRequestHandle));
            using var stream = new MemoryStream(message);
            Assert.That(RequestHandleReader.FromBinary(stream), Is.EqualTo(kRequestHandle));
        }

        /// <summary>
        /// The AuthenticationToken itself can be the field the decoder rejects;
        /// the reader skips it by its encoded length.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void FromBinaryReadsHandleWhenAuthenticationTokenIsAboveLimits(bool byteStringToken)
        {
            ReadRequest request = CreateOversizedRequest(false);
            request.RequestHeader.AuthenticationToken = byteStringToken
                ? new NodeId(ByteString.From(new byte[10 * kDecodeMaxStringLength]), 2)
                : new NodeId(new string('t', 10 * kDecodeMaxStringLength), 2);
            byte[] message = BinaryEncoder.EncodeMessage(request, CreateContext(0));
            ServiceMessageContext decodeContext = CreateContext(kDecodeMaxStringLength);
            decodeContext.MaxByteStringLength = kDecodeMaxStringLength;

            Assert.That(
                () => BinaryDecoder.DecodeMessage<IServiceRequest>(message, decodeContext),
                Throws.TypeOf<ServiceResultException>());
            Assert.That(RequestHandleReader.FromBinary(message), Is.EqualTo(kRequestHandle));
        }

        [Test]
        public void FromBinaryReadsHandleFromArraySegmentAndNonSeekableStream()
        {
            byte[] message = BinaryEncoder.EncodeMessage(CreateOversizedRequest(true), CreateContext(0));
            byte[] framed = new byte[message.Length + 16];
            message.CopyTo(framed, 8);

            Assert.That(
                RequestHandleReader.FromBinary(new ArraySegment<byte>(framed, 8, message.Length)),
                Is.EqualTo(kRequestHandle));
            Assert.That(RequestHandleReader.FromBinary(default(ArraySegment<byte>)), Is.Zero);
            using var nonSeekable = new NonSeekableStream(message);
            Assert.That(RequestHandleReader.FromBinary(nonSeekable), Is.EqualTo(kRequestHandle));
        }

        [TestCase(new byte[] { 0x40, 0x00 })]
        [TestCase(new byte[] { 0x80, 0x00 })]
        [TestCase(new byte[] { 0x06, 0x00 })]
        [TestCase(new byte[] { 0x03, 0x00, 0x00, 0xFE, 0xFF, 0xFF, 0xFF })]
        [TestCase(new byte[] { 0x03, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00, 0x41 })]
        public void FromBinaryReturnsZeroForInvalidNodeIdEncoding(byte[] message)
        {
            Assert.That(RequestHandleReader.FromBinary(message), Is.Zero);
        }

        [Test]
        public void FromBinaryReturnsZeroForFailingOrTruncatedNonSeekableStream()
        {
            byte[] message = BinaryEncoder.EncodeMessage(CreateOversizedRequest(true), CreateContext(0));

            using var throwing = new ThrowingStream();
            Assert.That(RequestHandleReader.FromBinary(throwing), Is.Zero);
            using var truncated = new NonSeekableStream(message.AsSpan(0, 10).ToArray());
            Assert.That(RequestHandleReader.FromBinary(truncated), Is.Zero);
            using var truncatedHandle = new NonSeekableStream(message.AsSpan(0, message.Length - 50).ToArray());
            Assert.That(RequestHandleReader.FromBinary(truncatedHandle), Is.EqualTo(kRequestHandle));
            // encoding id (four byte, 4) + token "session-token" (1 + 2 + 4 + 13)
            // + timestamp (8): the handle starts at offset 32.
            Assert.That(BitConverter.ToUInt32(message, 32), Is.EqualTo(kRequestHandle));
            using var shortHandle = new MemoryStream(message.AsSpan(0, 34).ToArray());
            Assert.That(RequestHandleReader.FromBinary(shortHandle), Is.Zero);
        }

        [TestCase(0)]
        [TestCase(3)]
        [TestCase(12)]
        public void FromBinaryReturnsZeroForTruncatedMessage(int length)
        {
            byte[] message = BinaryEncoder.EncodeMessage(CreateOversizedRequest(false), CreateContext(0));

            Assert.That(
                RequestHandleReader.FromBinary(message.AsSpan(0, length).ToArray()),
                Is.Zero);
        }

        [Test]
        public void FromBinaryReturnsZeroForNull()
        {
            Assert.That(RequestHandleReader.FromBinary((byte[]?)null), Is.Zero);
            Assert.That(RequestHandleReader.FromBinary((Stream?)null), Is.Zero);
        }

        [Test]
        public void FromJsonReadsHandleOfEncodedRequest()
        {
            ReadRequest request = CreateOversizedRequest(stringAuthenticationToken: true);

            foreach (JsonEncoderOptions options in new[] { JsonEncoderOptions.Compact, JsonEncoderOptions.Verbose })
            {
                using var memory = new MemoryStream();
                using (var encoder = new JsonEncoder(memory, CreateContext(0), options))
                {
                    encoder.EncodeMessage(request, request.TypeId);
                }

                Assert.That(
                    RequestHandleReader.FromJson(memory.ToArray(), CreateContext(0)),
                    Is.EqualTo(kRequestHandle));
            }
        }

        [TestCase("{\"UaTypeId\":\"i=629\",\"RequestHeader\":{\"RequestHandle\":42}}", 42u)]
        [TestCase("{\"NodesToRead\":[],\"RequestHeader\":{\"Timestamp\":\"x\",\"RequestHandle\":42},\"UaTypeId\":\"i=629\"}", 42u)]
        [TestCase("{\"Other\":{\"RequestHandle\":1},\"RequestHeader\":{\"RequestHandle\":42}}", 42u)]
        [TestCase("{\"List\":[{\"RequestHeader\":{\"RequestHandle\":1}}],\"RequestHeader\":{\"RequestHandle\":42}}", 42u)]
        [TestCase("{\"RequestHeader\":{\"RequestHandle\":42}, broken", 42u)]
        [TestCase("{\"UaBody\":{\"RequestHeader\":{\"RequestHandle\":42}}}", 0u)]
        [TestCase("{\"Other\":{\"RequestHeader\":{\"RequestHandle\":42}}}", 0u)]
        [TestCase("{\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}", 0u)]
        [TestCase("{\"UaTypeId\":\"i=629\",\"Body\":{\"RequestHeader\":{\"RequestHandle\":1}}}", 0u)]
        [TestCase("{\"Body\":{\"RequestHeader\":{\"RequestHandle\":1}},\"RequestHeader\":{\"RequestHandle\":42}}", 42u)]
        [TestCase("{\"UaTypeId\":\"i=629\",\"Body\":{\"RequestHeader\":{\"RequestHandle\":1}},\"RequestHeader\":{\"RequestHandle\":42}}", 42u)]
        [TestCase("{\"RequestHeader\":{\"RequestHandle\":42},\"Body\":{\"RequestHeader\":{\"RequestHandle\":1}},\"UaTypeId\":\"i=629\"}", 42u)]
        [TestCase("{\"UaTypeId\":\"i=15901\",\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}", 42u)]
        [TestCase("{\"UaTypeId\":\"nsu=http://opcfoundation.org/UA/;i=15901\",\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}", 42u)]
        [TestCase("{\"UaTypeId\":\"nsu=http://other.org/;i=15901\",\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}", 0u)]
        [TestCase("{\"UaTypeId\":15901,\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}", 42u)]
        [TestCase("{\"UaTypeId\":[\"i=15901\"],\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}", 0u)]
        [TestCase("{\"UaTypeId\":\"i=15901\",\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}, broken", 42u)]
        [TestCase("{\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}},\"UaTypeId\":\"i=15901\"}", 42u)]
        [TestCase("{\"RequestHeader\":{\"RequestHandle\":1},\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}},\"UaTypeId\":\"i=15901\"}", 42u)]
        [TestCase("{\"UaTypeId\":\"i=15901\",\"RequestHeader\":{\"RequestHandle\":42}}", 0u)]
        [TestCase("{\"UaTypeId\":\"i=15901\",\"Body\":{\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}}", 0u)]
        [TestCase("{\"RequestHandle\":42}", 0u)]
        [TestCase("{\"RequestHeader\":{\"RequestHandle\":\"42\"}}", 0u)]
        [TestCase("{\"RequestHeader\":{\"RequestHandle\":-1}}", 0u)]
        [TestCase("{\"RequestHeader\": broken {\"RequestHandle\":42}}", 0u)]
        [TestCase("", 0u)]
        [TestCase("junk!", 0u)]
        public void FromJsonFindsOnlyTheRequestHeaderHandle(string json, uint expected)
        {
            Assert.That(
                RequestHandleReader.FromJson(Encoding.UTF8.GetBytes(json), CreateContext(0)),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// The fields are in any order: what precedes the handle, or the type that tells where
        /// it is, may be nested as deep as the decoder accepts it, which is more than the
        /// default of the JSON reader (64).
        /// </summary>
        [TestCase(100, 200, 42u)]
        [TestCase(200, 100, 0u)]
        public void HandleIsReadBehindANestedValue(int depth, int limit, uint expected)
        {
            string value = "\"Value\":" + new string('[', depth) + new string(']', depth);
            const string header = "\"RequestHeader\":{\"RequestHandle\":42}";
            ServiceMessageContext context = ServiceMessageContext.Create(m_telemetry);
            context.MaxEncodingNestingLevels = limit;

            Assert.That(
                RequestHandleReader.FromJson(
                    Encoding.UTF8.GetBytes("{\"UaTypeId\":\"i=629\"," + value + "," + header + "}"), context),
                Is.EqualTo(expected));
            Assert.That(
                RequestHandleReader.FromJson(
                    Encoding.UTF8.GetBytes("{\"Body\":{" + header + "," + value + "},\"UaTypeId\":\"i=15901\"}"),
                    context),
                Is.EqualTo(expected));
            Assert.That(
                RequestHandleReader.FromOpenApiEnvelope(
                    Encoding.UTF8.GetBytes("{\"ServiceId\":\"i=629\",\"Body\":{" + value + "," + header + "}}"),
                    context),
                Is.EqualTo(expected));
            Assert.That(
                RequestHandleReader.FromJsonResponse(
                    Encoding.UTF8.GetBytes(
                        "{" + value + ",\"ResponseHeader\":{\"RequestHandle\":42},\"UaTypeId\":\"i=632\"}"),
                    context),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// The envelope of the OpenAPI mapping (OPC 10000-6 G.3) has no UaTypeId and the
        /// request in its Body.
        /// </summary>
        [TestCase("{\"ServiceId\":\"i=629\",\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}", 42u)]
        [TestCase("{\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}},\"ServiceId\":\"i=629\"}", 42u)]
        [TestCase("{\"RequestHeader\":{\"RequestHandle\":1},\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}", 42u)]
        [TestCase("{\"ServiceId\":\"i=629\",\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}, broken", 42u)]
        [TestCase("{\"ServiceId\":\"i=629\",\"RequestHeader\":{\"RequestHandle\":42}}", 0u)]
        [TestCase("{\"ServiceId\":\"i=629\",\"Body\":{\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}}", 0u)]
        [TestCase("", 0u)]
        public void FromOpenApiEnvelopeFindsTheHandleInTheBody(string json, uint expected)
        {
            Assert.That(
                RequestHandleReader.FromOpenApiEnvelope(Encoding.UTF8.GetBytes(json), CreateContext(0)),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// A SessionlessInvoke envelope has a UaTypeId and a ServiceId that is a number. The
        /// decoder accepts a number for the NodeId of the other envelope as well.
        /// </summary>
        [TestCase("{\"ServiceId\":\"i=629\",\"Body\":{}}", true)]
        [TestCase("{\"Body\":{\"UaTypeId\":\"i=629\"},\"LocaleIds\":[\"en\"],\"ServiceId\":\"i=629\"}", true)]
        [TestCase("{\"ServiceId\":\"i=629\", broken", true)]
        [TestCase("{\"ServiceId\":629,\"Body\":{}}", true)]
        [TestCase("{\"Body\":{\"UaTypeId\":\"i=629\"},\"ServiceId\":629}", true)]
        [TestCase("{\"ServiceId\":629,\"Body\":{} broken", true)]
        [TestCase("{\"ServiceId\":629,\"UaTypeId\":\"i=15901\",\"Body\":{}}", false)]
        [TestCase("{\"ServiceId\":629,\"Body\":{},\"UaTypeId\":\"i=15901\"}", false)]
        [TestCase("{\"ServiceId\":\"i=629\",\"UaTypeId\":\"i=15901\",\"Body\":{}}", false)]
        [TestCase("{\"ServiceId\":\"i=629\",\"Body\":{},\"UaTypeId\":\"i=15901\"}", false)]
        [TestCase("{\"UaTypeId\":\"i=15901\",\"ServiceId\":\"i=629\",\"Body\":{}}", false)]
        [TestCase("{\"ServiceId\":\"i=629\",\"Body\":{\"UaTypeId\":\"i=15901\"}}", true)]
        [TestCase("{\"ServiceId\":\"i=629\",\"Body\":{} broken", true)]
        [TestCase("{\"ServiceId\":null,\"Body\":{}}", false)]
        [TestCase("{\"UaTypeId\":\"i=15901\",\"ServiceId\":629,\"Body\":{}}", false)]
        [TestCase("{\"UaTypeId\":\"i=629\",\"RequestHeader\":{}}", false)]
        [TestCase("{\"Body\":{\"ServiceId\":\"i=629\"}}", false)]
        [TestCase("{\"ServiceId\":", false)]
        [TestCase("{\"Body\": broken", false)]
        [TestCase("[\"ServiceId\",\"i=629\"]", false)]
        [TestCase("{}", false)]
        [TestCase("", false)]
        public void OpenApiEnvelopeIsRecognizedByItsServiceId(string json, bool expected)
        {
            Assert.That(
                Opc.Ua.Bindings.OpenApiMessageEnvelope.IsEnvelope(
                    Encoding.UTF8.GetBytes(json), ServiceMessageContext.Create(m_telemetry)),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// What is recognized as an envelope is decoded as one.
        /// </summary>
        [TestCase("629")]
        [TestCase("\"i=629\"")]
        public void OpenApiEnvelopeIsDecodedForEachFormOfTheServiceId(string serviceId)
        {
            byte[] message = Encoding.UTF8.GetBytes(
                "{\"ServiceId\":" + serviceId + ",\"Body\":{\"RequestHeader\":{\"RequestHandle\":42}}}");
            ServiceMessageContext context = ServiceMessageContext.Create(m_telemetry);

            Assert.That(Opc.Ua.Bindings.OpenApiMessageEnvelope.IsEnvelope(message, context), Is.True);
            IServiceRequest request = Opc.Ua.Bindings.OpenApiMessageEnvelope.Decode<IServiceRequest>(
                message, context, out _);
            Assert.That(request, Is.InstanceOf<ReadRequest>());
            Assert.That(request.RequestHeader!.RequestHandle, Is.EqualTo(42u));
        }

        /// <summary>
        /// The fields are in any order: the Body before the ServiceId may be nested as deep as
        /// the decoder accepts it, which is more than the default of the JSON reader (64).
        /// </summary>
        [TestCase(100, 200, true)]
        [TestCase(200, 100, false)]
        public void OpenApiEnvelopeIsRecognizedBehindANestedBody(int depth, int limit, bool expected)
        {
            string json = "{\"Body\":{\"Value\":" +
                new string('[', depth) +
                new string(']', depth) +
                "},\"ServiceId\":\"i=629\"}";
            ServiceMessageContext context = ServiceMessageContext.Create(m_telemetry);
            context.MaxEncodingNestingLevels = limit;

            Assert.That(
                Opc.Ua.Bindings.OpenApiMessageEnvelope.IsEnvelope(Encoding.UTF8.GetBytes(json), context),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// The same for a response, whose envelope has another type.
        /// </summary>
        [TestCase("{\"UaTypeId\":\"i=632\",\"ResponseHeader\":{\"RequestHandle\":42}}", 42u)]
        [TestCase("{\"UaTypeId\":\"i=632\",\"Body\":{\"ResponseHeader\":{\"RequestHandle\":42}}}", 0u)]
        [TestCase("{\"UaTypeId\":\"i=20999\",\"Body\":{\"ResponseHeader\":{\"RequestHandle\":42}}}", 42u)]
        [TestCase("{\"UaTypeId\":\"i=15901\",\"Body\":{\"ResponseHeader\":{\"RequestHandle\":42}}}", 0u)]
        public void FromJsonResponseFindsOnlyTheResponseHeaderHandle(string json, uint expected)
        {
            Assert.That(
                RequestHandleReader.FromJsonResponse(Encoding.UTF8.GetBytes(json), CreateContext(0)),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// The RequestHeader of a SessionlessInvoke request is in its body
        /// (OPC 10000-4 §6.3.2).
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void ReadsHandleInSessionlessInvokeRequest(bool emptyLists)
        {
            var request = new SessionlessInvokeRequest
            {
                NamespaceUris = emptyLists ? default : ["urn:a", null, string.Empty],
                ServerUris = emptyLists ? [] : ["urn:b"],
                LocaleIds = emptyLists ? default : ["en", "de"],
                ServiceId = DataTypes.ReadRequest,
                Request = CreateOversizedRequest(stringAuthenticationToken: true)
            };
            byte[] message = BinaryEncoder.EncodeMessage(request, CreateContext(0));
            using var memory = new MemoryStream();
            using (var encoder = new JsonEncoder(memory, CreateContext(0), JsonEncoderOptions.Compact))
            {
                encoder.EncodeMessage(request, request.TypeId);
            }

            Assert.That(RequestHandleReader.FromBinary(message), Is.EqualTo(kRequestHandle));
            Assert.That(
                RequestHandleReader.FromJson(memory.ToArray(), CreateContext(0)),
                Is.EqualTo(kRequestHandle));

            // truncated in the envelope, and with string and array lengths beyond the message
            for (int length = 0; length < 40; length++)
            {
                Assert.That(RequestHandleReader.FromBinary(message.AsSpan(0, length).ToArray()), Is.Zero);
            }
            byte[] damaged = (byte[])message.Clone();
            damaged[8] = 0xFF; // the namespaceUris follow the encoding id and the urisVersion
            damaged[9] = 0xFF;
            damaged[10] = 0xFF;
            damaged[11] = 0x7F;
            Assert.That(RequestHandleReader.FromBinary(damaged), Is.Zero);
        }

        /// <summary>
        /// The encoding id may also be written in the longer numeric form
        /// (OPC 10000-6 §5.2.2.9).
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void ReadsHandleAfterNumericEncodingId(bool envelope)
        {
            ReadRequest read = CreateOversizedRequest(stringAuthenticationToken: true);
            IServiceRequest request = envelope
                ? new SessionlessInvokeRequest { ServiceId = DataTypes.ReadRequest, Request = read }
                : read;
            byte[] fourByte = BinaryEncoder.EncodeMessage(request, CreateContext(0));
            Assert.That(fourByte[0], Is.EqualTo(1), "The encoder writes the four byte form.");
            byte[] numeric = [2, 0, 0, fourByte[2], fourByte[3], 0, 0, .. fourByte.AsSpan(4)];

            Assert.That(RequestHandleReader.FromBinary(numeric), Is.EqualTo(kRequestHandle));
            for (int length = 0; length < 30; length++)
            {
                Assert.That(RequestHandleReader.FromBinary(numeric.AsSpan(0, length).ToArray()), Is.Zero);
            }

            // the same identifier in another namespace is not the envelope
            numeric[1] = 1;
            Assert.That(
                RequestHandleReader.FromBinary(numeric),
                envelope ? Is.Not.EqualTo(kRequestHandle) : Is.EqualTo(kRequestHandle));
        }

        [Test]
        public void CreateFaultEchoesRequestHandleOfUndecodedRequest()
        {
            ILogger logger = m_telemetry.CreateLogger<RequestHandleReaderTests>();
            DateTime before = DateTime.UtcNow.AddSeconds(-1);

            ServiceFault fault = EndpointBase.CreateFault(
                logger,
                null,
                new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded),
                kRequestHandle);

            Assert.That(fault.ResponseHeader.RequestHandle, Is.EqualTo(kRequestHandle));
            Assert.That(fault.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            Assert.That((DateTime)fault.ResponseHeader.Timestamp, Is.GreaterThan(before));

            // the handle of a decoded request takes precedence
            fault = EndpointBase.CreateFault(
                logger,
                new ReadRequest { RequestHeader = new RequestHeader { RequestHandle = 7 } },
                new ServiceResultException(StatusCodes.BadSecurityPolicyRejected),
                kRequestHandle);
            Assert.That(fault.ResponseHeader.RequestHandle, Is.EqualTo(7u));
        }

        private sealed class ThrowingStream : MemoryStream
        {
            public override int ReadByte()
            {
                throw new IOException("read failed");
            }
        }

        private sealed class NonSeekableStream : MemoryStream
        {
            public NonSeekableStream(byte[] buffer)
                : base(buffer, writable: false)
            {
            }

            public override bool CanSeek => false;
        }

        private ServiceMessageContext CreateContext(int maxStringLength)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(m_telemetry);
            context.MaxStringLength = maxStringLength;
            context.MaxMessageSize = 0;
            return context;
        }

        private static ReadRequest CreateOversizedRequest(bool stringAuthenticationToken)
        {
            return new ReadRequest
            {
                RequestHeader = new RequestHeader
                {
                    AuthenticationToken = stringAuthenticationToken
                        ? new NodeId("session-token", 0)
                        : new NodeId(Guid.NewGuid(), 1),
                    Timestamp = DateTime.UtcNow,
                    RequestHandle = kRequestHandle,
                    TimeoutHint = 10000
                },
                NodesToRead =
                [
                    new ReadValueId
                    {
                        NodeId = new NodeId(new string('n', 10 * kDecodeMaxStringLength), 1),
                        AttributeId = Attributes.Value
                    }
                ]
            };
        }
    }
}
