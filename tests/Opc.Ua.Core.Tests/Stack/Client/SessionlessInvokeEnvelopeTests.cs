// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Client
{
    /// <summary>
    /// Tests the messages of the client side of the SessionlessInvoke envelope
    /// (OPC 10000-4 §6.3.2).
    /// </summary>
    [TestFixture]
    [Category("SessionLess")]
    [Parallelizable]
    public sealed class SessionlessInvokeEnvelopeTests
    {
        private readonly ServiceMessageContext m_context =
            ServiceMessageContext.Create(NUnitTelemetryContext.Create());

        [Test]
        public void TheBodyStandsForTheRequestInIt()
        {
            var request = new ReadRequest { MaxAge = 5 };
            SessionlessInvokeBody body = Body(request);
            var header = new RequestHeader { RequestHandle = 7 };
            body.RequestHeader = header;

            Assert.Multiple(() =>
            {
                Assert.That(request.RequestHeader, Is.SameAs(header));
                Assert.That(body.RequestHeader, Is.SameAs(header));
                Assert.That(body.TypeId, Is.EqualTo(request.TypeId));
                Assert.That(body.BinaryEncodingId, Is.EqualTo(request.BinaryEncodingId));
                Assert.That(body.XmlEncodingId, Is.EqualTo(request.XmlEncodingId));
            });
        }

        [Test]
        public void TheBodyIsClonedAndComparedWithTheRequestInIt()
        {
            SessionlessInvokeBody body = Body(new ReadRequest { MaxAge = 5 });
            var clone = (SessionlessInvokeBody)body.Clone();

            Assert.Multiple(() =>
            {
                Assert.That(clone.Request, Is.Not.SameAs(body.Request));
                Assert.That(body.IsEqual(body), Is.True);
                Assert.That(body.IsEqual(clone), Is.True);
                Assert.That(body.IsEqual(Body(new ReadRequest { MaxAge = 6 })), Is.False);
                Assert.That(body.IsEqual(body.Request), Is.False);
                Assert.That(body.IsEqual(null), Is.False);
            });
        }

        [Test]
        public void UnwrapReturnsTheRequestOfTheService()
        {
            var request = new ReadRequest();

            Assert.Multiple(() =>
            {
                Assert.That(SessionlessInvokeBody.Unwrap(request), Is.SameAs(request));
                Assert.That(
                    SessionlessInvokeBody.Unwrap(new SessionlessInvokeRequest { Request = request }),
                    Is.SameAs(request));
                Assert.That(
                    SessionlessInvokeBody.Unwrap(new SessionlessInvokeRequest { Request = Body(request) }),
                    Is.SameAs(request));
                var empty = new SessionlessInvokeRequest();
                Assert.That(SessionlessInvokeBody.Unwrap(empty), Is.SameAs(empty));
            });
        }

        /// <summary>
        /// The indexes of a version are only valid on the connection it was read on.
        /// </summary>
        [Test]
        public void ABodyIsNotEncodedForAnotherConnection()
        {
            var connection = new SessionlessInvokeConnection();
            var body = new SessionlessInvokeBody(new ReadRequest(), m_context, null, null, connection);
            var envelope = new SessionlessInvokeRequest { UrisVersion = 1, Request = body };
            Assert.That(BinaryEncoder.EncodeMessage(envelope, m_context), Is.Not.Empty);
            Assert.That(body.IsOutdated, Is.False);

            connection.Lose();

            AssertThrows(() => BinaryEncoder.EncodeMessage(envelope, m_context), StatusCodes.BadInvalidState);
            Assert.That(body.IsOutdated, Is.True);
        }

        /// <summary>
        /// The body has indexes and mappings of its own. Those of the encoder are used again
        /// after it, also if it cannot be encoded.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void TheEncoderKeepsItsOwnMappings(bool fails)
        {
            var context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            context.NamespaceUris.Append("urn:sessionless:outer");
            var ofCaller = new NamespaceTable();
            ofCaller.Append("urn:sessionless:other");
            ofCaller.Append("urn:sessionless:outer");
            var body = new SessionlessInvokeBody(
                fails
                    ? new HistoryReadRequest { HistoryReadDetails = new ExtensionObject(new FailingEncodeable()) }
                    : new BrowseNextRequest(),
                m_context,
                [0, 7],
                null);
            using var encoder = new BinaryEncoder(context);
            encoder.SetMappingTables(ofCaller, null);

            encoder.WriteNodeId(null, new NodeId(5, 1));
            int start = encoder.Position;
            if (fails)
            {
                AssertThrows(() => body.Encode(encoder), StatusCodes.BadEncodingError);
            }
            else
            {
                body.Encode(encoder);
            }
            int end = encoder.Position;
            encoder.WriteNodeId(null, new NodeId(5, 1));
            byte[] message = encoder.CloseAndReturnBuffer()!;

            Assert.That(encoder.Context, Is.SameAs(context));
            Assert.That(
                message.AsSpan(end).ToArray(),
                Is.EqualTo(message.AsSpan(0, start).ToArray()));
            Assert.That(message[1], Is.EqualTo(2), "the encoder maps the index");
        }

#if NET
        /// <summary>
        /// The body is encoded in the buffers of the message, not in one of its own.
        /// </summary>
        [Test]
        public void ALargeBinaryBodyIsNotCopied()
        {
            const int size = 1 << 20;
            var request = new WriteRequest
            {
                NodesToWrite =
                [
                    new WriteValue { Value = new DataValue(new Variant(new ByteString(new byte[size]))) }
                ]
            };
            m_context.MaxByteStringLength = size;
            var envelope = new SessionlessInvokeRequest { Request = Body(request) };
            byte[] buffer = new byte[size + 1024];
            long allocated = 0;
            for (int ii = 0; ii < 3; ii++)
            {
                using var stream = new MemoryStream(buffer);
                using var encoder = new BinaryEncoder(stream, m_context, true);
                long before = GC.GetAllocatedBytesForCurrentThread();
                encoder.EncodeMessage(envelope, envelope.TypeId);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }

            Assert.That(allocated, Is.LessThan(size / 10));
        }
#endif

        [Test]
        public void TheBodyIsNeitherDecodedNorEncodedAsXml()
        {
            SessionlessInvokeBody body = Body(new ReadRequest());
            using var decoder = new BinaryDecoder(Array.Empty<byte>(), m_context);
            using var encoder = new XmlEncoder(m_context);

            AssertThrows(() => body.Decode(decoder), StatusCodes.BadDecodingError);
            AssertThrows(() => body.Encode(encoder), StatusCodes.BadEncodingError);
        }

        [TestCase(RequestEncoding.Binary)]
        [TestCase(RequestEncoding.Json)]
        public void ADecodedResponseCanBeClonedAndCompared(RequestEncoding encoding)
        {
            SessionlessInvokeResponse response = RoundTrip(
                new ReadResponse { Results = [new DataValue(new Variant(42))] }, encoding);
            var clone = (SessionlessInvokeResponse)response.Clone();
            IServiceResponse decoded = response.Response;

            Assert.Multiple(() =>
            {
                Assert.That(response.ServiceId, Is.EqualTo(DataTypes.ReadResponse));
                Assert.That(response.Response, Is.InstanceOf<ReadResponse>());
                Assert.That(response.Response, Is.SameAs(decoded), "decoded once");
                Assert.That(response.ResponseHeader, Is.SameAs(response.Response.ResponseHeader));
                Assert.That(clone.Response, Is.Not.SameAs(response.Response));
                Assert.That(clone.IsEqual(response), Is.True);
                Assert.That(
                    response.IsEqual(RoundTrip(new ReadResponse(), encoding)),
                    Is.False);
            });
            var decodedClone = (SessionlessInvokeResponse)response.Clone();
            Assert.That(decodedClone.Response, Is.Not.SameAs(response.Response));
            Assert.That(decodedClone.IsEqual(response), Is.True);
        }

        [Test]
        public void ABinaryBodyThatIsLongerThanTheResponseIsRefused()
        {
            byte[] message = Encode(new ReadResponse());
            using var stream = new MemoryStream([.. message, 0]);
            IServiceResponse response = ServiceResponseDecoder.FromBinary(stream, m_context);

            AssertThrows(
                () => ((SessionlessInvokeResponse)response).DecodeBody(m_context),
                StatusCodes.BadDecodingError);
        }

        [Test]
        public void AJsonEnvelopeWithoutBodyIsRefused()
        {
            byte[] message = Encoding.UTF8.GetBytes(
                "{\"UaTypeId\":\"i=" + DataTypes.SessionlessInvokeResponseType + "\",\"ServiceId\":632}");

            AssertThrows(
                () => ServiceResponseDecoder.FromJson(message, m_context),
                StatusCodes.BadDecodingError);
        }

        [Test]
        public void AResponseWithoutEncodedBodyHasNoneToDecode()
        {
            var response = new SessionlessInvokeResponse(new ReadResponse(), includeUris: false);

            AssertThrows(() => response.DecodeBody(m_context), StatusCodes.BadDecodingError);
            using var decoder = new XmlDecoder(
                Opc.Ua.XmlElement.From("<a xmlns=\"" + Ua.Namespaces.OpcUaXsd + "\"/>"), m_context);
            decoder.PushNamespace(Ua.Namespaces.OpcUaXsd);
            AssertThrows(
                () => new SessionlessInvokeResponse().Decode(decoder), StatusCodes.BadDecodingError);
        }

        [Test]
        public void ABodyThatIsNoResponseIsRefused()
        {
            var envelope = new SessionlessInvokeResponse(new ReadResponse(), includeUris: false);
            byte[] message = BinaryEncoder.EncodeMessage(envelope, m_context);
            using var stream = new MemoryStream(message);
            // the envelope says that the body is a request
            int serviceId = message.Length - Encode(new ReadResponse(), body: true).Length - sizeof(uint);
            BitConverter.GetBytes(DataTypes.ReadRequest).CopyTo(message, serviceId);

            IServiceResponse response = ServiceResponseDecoder.FromBinary(stream, m_context);

            AssertThrows(() => _ = response.ResponseHeader, StatusCodes.BadDecodingError);
        }

        [Test]
        public void AStreamThatCannotSeekIsDecoded()
        {
            using var stream = new ForwardOnlyStream(Encode(new ReadResponse
            {
                Results = [new DataValue(new Variant(42))]
            }));

            var response = (SessionlessInvokeResponse)ServiceResponseDecoder.FromBinary(stream, m_context);

            Assert.That(((ReadResponse)response.Response).Results[0].WrappedValue, Is.EqualTo(new Variant(42)));
        }

        /// <summary>
        /// The body is what is left of the message, so its end has to be known. The decoder of
        /// a response sees to that; another one is refused.
        /// </summary>
        [Test]
        public void ABinaryBodyWithoutKnownEndIsRefused()
        {
            // no NamespaceUris, no ServerUris, ServiceId 0
            using var stream = new ForwardOnlyStream(new byte[12]);
            using var decoder = new BinaryDecoder(stream, m_context);

            AssertThrows(() => new SessionlessInvokeResponse().Decode(decoder), StatusCodes.BadDecodingError);
        }

        private SessionlessInvokeBody Body(IServiceRequest request)
        {
            return new SessionlessInvokeBody(request, m_context, null, null);
        }

        private byte[] Encode(IServiceResponse response, bool body = false)
        {
            if (!body)
            {
                return BinaryEncoder.EncodeMessage(
                    new SessionlessInvokeResponse(response, includeUris: true), m_context);
            }
            using var encoder = new BinaryEncoder(m_context);
            response.Encode(encoder);
            return encoder.CloseAndReturnBuffer()!;
        }

        private SessionlessInvokeResponse RoundTrip(IServiceResponse response, RequestEncoding encoding)
        {
            if (encoding == RequestEncoding.Binary)
            {
                using var binary = new MemoryStream(Encode(response));
                return (SessionlessInvokeResponse)ServiceResponseDecoder.FromBinary(binary, m_context);
            }
            var envelope = new SessionlessInvokeResponse(response, includeUris: true);
            using var stream = new MemoryStream();
            using (var encoder = new JsonEncoder(stream, m_context, JsonEncoderOptions.Compact))
            {
                encoder.EncodeMessage(envelope, envelope.TypeId);
            }
            return (SessionlessInvokeResponse)ServiceResponseDecoder.FromJson(stream.ToArray(), m_context);
        }

        private sealed class FailingEncodeable : IEncodeable
        {
            public ExpandedNodeId TypeId => DataTypeIds.ReadRawModifiedDetails;

            public ExpandedNodeId BinaryEncodingId => ObjectIds.ReadRawModifiedDetails_Encoding_DefaultBinary;

            public ExpandedNodeId XmlEncodingId => ExpandedNodeId.Null;

            public void Encode(IEncoder encoder)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingError);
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

        private static void AssertThrows(Action code, StatusCode expected)
        {
            Assert.That(
                code,
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(expected));
        }

        private sealed class ForwardOnlyStream(byte[] buffer) : MemoryStream(buffer)
        {
            public override bool CanSeek => false;
        }
    }
}
