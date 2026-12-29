// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Encoders.Tests
{
    /// <summary>
    /// Tests that the requests of a channel share a decoded authentication token only if
    /// they carry the same bytes, and that everything else decodes as without the cache.
    /// </summary>
    [TestFixture]
    [Category("Encoders")]
    [Parallelizable(ParallelScope.All)]
    public class AuthenticationTokenCacheTests
    {
        /// <summary>
        /// The type id of a ReadRequest has 4 bytes; the token starts behind it with the
        /// encoding byte and the namespace index.
        /// </summary>
        private const int kTokenOffset = 4;
        private const int kTokenLengthOffset = kTokenOffset + 3;

        [Test]
        public void SameTokenIsDecodedOnce([Values(64, 4096)] int chunkSize)
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId token = CreateToken(1, 32);

            NodeId first = Decode(Encode(context, token), context, cache, chunkSize);
            NodeId second = Decode(Encode(context, token), context, cache, chunkSize);

            Assert.That(first, Is.EqualTo(token));
            Assert.That(second, Is.EqualTo(token));
            Assert.That(second.GetHashCode(), Is.EqualTo(token.GetHashCode()));
            Assert.That(GetArray(second), Is.SameAs(GetArray(first)));
        }

        [Test]
        public void MessageFactoryAndTokenCacheWorkTogether([Values(48, 4096)] int chunkSize)
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId token = CreateToken(1, 32);
            byte[] message = Encode(context, token);
            int created = 0;
            IEncodeable? CreateMessage(NodeId typeId)
            {
                created++;
                return new ReadRequest();
            }

            NodeId first = DecodeRequest(message, context, cache, chunkSize, CreateMessage)
                .RequestHeader.AuthenticationToken;
            NodeId second = DecodeRequest(message, context, cache, chunkSize, CreateMessage)
                .RequestHeader.AuthenticationToken;

            Assert.That(created, Is.EqualTo(2));
            Assert.That(first, Is.EqualTo(token));
            Assert.That(second, Is.EqualTo(token));
            Assert.That(GetArray(second), Is.SameAs(GetArray(first)));
        }

        [Test]
        public void TokenThatSpansChunksIsDecodedWithoutTheCache([Values(1, 7, 20)] int chunkSize)
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId token = CreateToken(1, 32);
            NodeId cached = Decode(Encode(context, token), context, cache);

            NodeId split = Decode(Encode(context, token), context, cache, chunkSize);

            Assert.That(split, Is.EqualTo(token));
            Assert.That(GetArray(split), Is.Not.SameAs(GetArray(cached)));
            Assert.That(
                GetArray(Decode(Encode(context, token), context, cache)),
                Is.SameAs(GetArray(cached)));
        }

        [Test]
        public void OpaqueTypeIdDoesNotReplaceTheToken()
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId token = CreateToken(1, 32);
            NodeId first = Decode(Encode(context, token), context, cache);
            using var stream = new MemoryStream();
            using (var encoder = new BinaryEncoder(stream, context, true))
            {
                encoder.WriteNodeId(null, CreateToken(2, 32));
            }

            Assert.That(
                () => Decode(stream.ToArray(), context, cache),
                Throws.TypeOf<ServiceResultException>());

            Assert.That(
                GetArray(Decode(Encode(context, token), context, cache)),
                Is.SameAs(GetArray(first)));
        }

        [Test]
        public void TokenDoesNotReferenceTheMessage()
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId token = CreateToken(1, 32);
            byte[] message = Encode(context, token);

            NodeId first = Decode(message, context, cache);
            Array.Clear(message, 0, message.Length);

            Assert.That(first, Is.EqualTo(token));
            Assert.That(Decode(Encode(context, token), context, cache), Is.EqualTo(token));
        }

        [Test]
        public void AlternatingTokensOfTwoSessionsAreNotMixedUp()
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId[] tokens = [CreateToken(1, 32), CreateToken(2, 32)];

            for (int ii = 0; ii < 10; ii++)
            {
                NodeId expected = tokens[ii % 2];
                Assert.That(Decode(Encode(context, expected), context, cache), Is.EqualTo(expected));
            }
        }

        [Test]
        public void AnyChangedByteYieldsTheTokenThatWasSent(
            [Values(1, 8, 13, 32, 128)] int length,
            [Values(0x01, 0x80)] int bit)
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId token = CreateToken(1, length);

            for (int ii = 0; ii < length; ii++)
            {
                Assert.That(Decode(Encode(context, token), context, cache), Is.EqualTo(token));

                byte[] bytes = (byte[])GetArray(token).Clone();
                bytes[ii] ^= (byte)bit;
                var changed = new NodeId(ByteString.From(bytes));
                NodeId decoded = Decode(Encode(context, changed), context, cache);

                Assert.That(decoded, Is.EqualTo(changed));
                Assert.That(decoded, Is.Not.EqualTo(token));
            }
        }

        [Test]
        public void ChangedLengthOrNamespaceYieldsTheTokenThatWasSent()
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId token = CreateToken(1, 32);
            NodeId[] others =
            [
                new NodeId(ByteString.From(GetArray(token).AsSpan(0, 31).ToArray())),
                new NodeId(ByteString.From([.. GetArray(token), 0])),
                new NodeId(ByteString.From(GetArray(token)), 1),
                new NodeId(ByteString.Empty)
            ];

            foreach (NodeId other in others)
            {
                Assert.That(Decode(Encode(context, token), context, cache), Is.EqualTo(token));

                NodeId decoded = Decode(Encode(context, other), context, cache);

                Assert.That(decoded, Is.EqualTo(other));
                Assert.That(decoded.NamespaceIndex, Is.EqualTo(other.NamespaceIndex));
                Assert.That(decoded, Is.Not.EqualTo(token));
            }
        }

        [Test]
        public void TokensThatAreNotOpaqueDecodeAsBefore()
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId opaque = CreateToken(1, 32);
            NodeId[] tokens =
            [
                NodeId.Null,
                new NodeId(5u),
                new NodeId(70000u, 300),
                new NodeId("token", 1),
                new NodeId(new Guid("8f1b7d5c-6d3e-4c1c-9b7f-0f6f0a3f1d11"), 1)
            ];

            foreach (NodeId token in tokens)
            {
                Assert.That(Decode(Encode(context, opaque), context, cache), Is.EqualTo(opaque));
                NodeId decoded = Decode(Encode(context, token), context, cache);
                Assert.That(decoded, Is.EqualTo(token));
                Assert.That(decoded.IdType, Is.EqualTo(token.IdType));
            }
        }

        [Test]
        public void OtherOpaqueNodeIdsOfTheRequestAreNotCached()
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId token = CreateToken(1, 32);
            NodeId node = CreateToken(2, 32);
            byte[] message = Encode(context, token, node, token);

            ReadRequest first = DecodeRequest(message, context, cache);
            ReadRequest second = DecodeRequest(message, context, cache);

            Assert.That(second.NodesToRead[0].NodeId, Is.EqualTo(node));
            Assert.That(second.NodesToRead[1].NodeId, Is.EqualTo(token));
            Assert.That(
                GetArray(second.NodesToRead[1].NodeId),
                Is.Not.SameAs(GetArray(second.RequestHeader.AuthenticationToken)));
            Assert.That(
                GetArray(second.RequestHeader.AuthenticationToken),
                Is.SameAs(GetArray(first.RequestHeader.AuthenticationToken)));

            // a token that is not opaque does not hand its place to the first opaque node id.
            ReadRequest numeric = DecodeRequest(Encode(context, new NodeId(5u), token), context, cache);
            Assert.That(
                GetArray(numeric.NodesToRead[0].NodeId),
                Is.Not.SameAs(GetArray(first.RequestHeader.AuthenticationToken)));
        }

        [Test]
        public void MalformedTokenFailsAsWithoutTheCache([Values(-1, int.MinValue, 33, 5000, int.MaxValue)] int length)
        {
            ServiceMessageContext context = CreateContext();
            NodeId token = CreateToken(1, 32);
            byte[] valid = Encode(context, token);
            byte[] malformed = (byte[])valid.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(kTokenLengthOffset), length);
            Assert.That(
                BinaryPrimitives.ReadInt32LittleEndian(valid.AsSpan(kTokenLengthOffset)),
                Is.EqualTo(32));

            AssertDecodesAlike(malformed, valid, context, token);
        }

        [Test]
        public void TruncatedTokenFailsAsWithoutTheCache()
        {
            ServiceMessageContext context = CreateContext();
            NodeId token = CreateToken(1, 32);
            byte[] valid = Encode(context, token);

            for (int length = kTokenOffset; length < kTokenLengthOffset + sizeof(int) + 32; length++)
            {
                AssertDecodesAlike(valid.AsSpan(0, length).ToArray(), valid, context, token);
            }
        }

        [Test]
        public void TokenAboveTheByteStringLimitIsRejectedEvenIfItIsCached()
        {
            ServiceMessageContext context = CreateContext();
            ServiceMessageContext strict = CreateContext();
            strict.MaxByteStringLength = 31;
            var cache = new AuthenticationTokenCache();
            byte[] message = Encode(context, CreateToken(1, 32));
            Decode(message, context, cache);

            ServiceResultException? error = Assert.Throws<ServiceResultException>(
                () => Decode(message, strict, cache));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void LongTokenIsNotKept()
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId longest = CreateToken(1, AuthenticationTokenCache.MaxTokenLength);
            NodeId tooLong = CreateToken(2, AuthenticationTokenCache.MaxTokenLength + 1);

            NodeId kept = Decode(Encode(context, longest), context, cache);
            NodeId first = Decode(Encode(context, tooLong), context, cache);
            NodeId second = Decode(Encode(context, tooLong), context, cache);

            Assert.That(first, Is.EqualTo(tooLong));
            Assert.That(GetArray(second), Is.Not.SameAs(GetArray(first)));
            Assert.That(
                GetArray(Decode(Encode(context, longest), context, cache)),
                Is.SameAs(GetArray(kept)));
        }

        [Test]
        public void SessionlessInvokeEnvelopeIsDecodedWithoutTheCache()
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            NodeId token = CreateToken(1, 32);
            NodeId other = CreateToken(2, 32);
            NodeId cached = Decode(Encode(context, token), context, cache);

            foreach (NodeId sent in new[] { token, other })
            {
                IServiceRequest envelope = BinaryDecoder.DecodeMessageWithThreadDecoder<IServiceRequest>(
                    new ArraySegment<byte>(EncodeEnvelope(context, sent)),
                    context,
                    SessionlessInvokeRequest.Create,
                    cache);

                Assert.That(envelope, Is.TypeOf<SessionlessInvokeRequest>());
                NodeId decoded = envelope.RequestHeader.AuthenticationToken;
                Assert.That(decoded, Is.EqualTo(sent));
                Assert.That(GetArray(decoded), Is.Not.SameAs(GetArray(cached)));
            }
            Assert.That(
                GetArray(Decode(Encode(context, token), context, cache)),
                Is.SameAs(GetArray(cached)));
        }

        [Test]
        public void DecoderDoesNotKeepTheCacheForTheNextMessage()
        {
            ServiceMessageContext context = CreateContext();
            var cache = new AuthenticationTokenCache();
            byte[] message = Encode(context, CreateToken(1, 32));

            NodeId cached = Decode(message, context, cache);
            NodeId other = Decode(message, context, null);
            NodeId otherChannel = Decode(message, context, new AuthenticationTokenCache());

            Assert.That(GetArray(other), Is.Not.SameAs(GetArray(cached)));
            Assert.That(GetArray(otherChannel), Is.Not.SameAs(GetArray(cached)));
        }

        [Test]
        public async Task ChannelsDecodeInParallelAndRequestsShareTheTokenAsync()
        {
            ServiceMessageContext context = CreateContext();
            var tasks = new List<Task>();
            for (int channel = 1; channel <= 8; channel++)
            {
                NodeId[] tokens = [CreateToken(channel, 32), CreateToken(channel + 100, 32)];
                byte[][] messages = [.. tokens.Select(token => Encode(context, token))];
                var sessions = new ConcurrentDictionary<NodeId, int>();
                sessions[tokens[0]] = 0;
                sessions[tokens[1]] = 1;
                var cache = new AuthenticationTokenCache();
                tasks.Add(Task.Run(async () =>
                {
                    // one request after the other is decoded, as under the gate of the
                    // channel, while the previous ones still look up their session.
                    var requests = new List<Task<int>>();
                    for (int ii = 0; ii < 1000; ii++)
                    {
                        NodeId decoded = Decode(messages[ii / 3 % 2], context, cache);
                        requests.Add(Task.Run(() => sessions.TryGetValue(decoded, out int id) ? id : -1));
                    }
                    int[] found = await Task.WhenAll(requests).ConfigureAwait(false);
                    Assert.That(found, Is.EqualTo(Enumerable.Range(0, 1000).Select(ii => ii / 3 % 2)));
                }));
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        /// <summary>
        /// Decodes the message with a cache that holds the token and without a cache, and
        /// asserts that both give the same token or the same error.
        /// </summary>
        private static void AssertDecodesAlike(
            byte[] message,
            byte[] valid,
            ServiceMessageContext context,
            NodeId token)
        {
            var cache = new AuthenticationTokenCache();
            Decode(valid, context, cache);

            (StatusCode Code, string? Message, NodeId Token) expected = TryDecode(message, context, null);
            (StatusCode Code, string? Message, NodeId Token) actual = TryDecode(message, context, cache);

            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(Decode(valid, context, cache), Is.EqualTo(token));
        }

        private static (StatusCode Code, string? Message, NodeId Token) TryDecode(
            byte[] message,
            ServiceMessageContext context,
            AuthenticationTokenCache? cache)
        {
            try
            {
                return (StatusCodes.Good, null, Decode(message, context, cache));
            }
            catch (ServiceResultException e)
            {
                return (e.StatusCode, e.Message, NodeId.Null);
            }
        }

        private static NodeId Decode(
            byte[] message,
            ServiceMessageContext context,
            AuthenticationTokenCache? cache,
            int chunkSize = int.MaxValue)
        {
            return DecodeRequest(message, context, cache, chunkSize).RequestHeader.AuthenticationToken;
        }

        private static ReadRequest DecodeRequest(
            byte[] message,
            ServiceMessageContext context,
            AuthenticationTokenCache? cache,
            int chunkSize = int.MaxValue,
            Func<NodeId, IEncodeable?>? createMessage = null)
        {
            var chunks = new List<ArraySegment<byte>>();
            int offset = 0;
            while (offset < message.Length)
            {
                int count = Math.Min(chunkSize, message.Length - offset);
                chunks.Add(new ArraySegment<byte>(message, offset, count));
                offset += count;
            }
            return BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(chunks, context, createMessage, cache);
        }

        private static byte[] Encode(ServiceMessageContext context, NodeId token, params NodeId[] nodes)
        {
            var request = new ReadRequest
            {
                RequestHeader = new RequestHeader { AuthenticationToken = token, RequestHandle = 7 },
                NodesToRead = nodes
                    .Select(node => new ReadValueId { NodeId = node, AttributeId = Attributes.Value })
                    .ToArray()
            };
            using var stream = new MemoryStream();
            using (var encoder = new BinaryEncoder(stream, context, true))
            {
                encoder.EncodeMessage(request, request.TypeId);
            }
            return stream.ToArray();
        }

        private static byte[] EncodeEnvelope(ServiceMessageContext context, NodeId token)
        {
            var request = new ReadRequest
            {
                RequestHeader = new RequestHeader { AuthenticationToken = token }
            };
            using var stream = new MemoryStream();
            using (var encoder = new BinaryEncoder(stream, context, true))
            {
                encoder.WriteNodeId(null, new NodeId(Objects.SessionlessInvokeRequestType_Encoding_DefaultBinary));
                encoder.WriteUInt32(null, 1);
                encoder.WriteStringArray(null, []);
                encoder.WriteStringArray(null, []);
                encoder.WriteStringArray(null, []);
                encoder.WriteUInt32(null, DataTypes.ReadRequest);
                request.Encode(encoder);
            }
            return stream.ToArray();
        }

        private static NodeId CreateToken(int seed, int length)
        {
            byte[] bytes = new byte[length];
            for (int ii = 0; ii < length; ii++)
            {
                bytes[ii] = (byte)((seed * 31) + ii);
            }
            return new NodeId(ByteString.From(bytes));
        }

        private static byte[] GetArray(NodeId nodeId)
        {
            Assert.That(nodeId.TryGetValue(out ByteString identifier), Is.True);
            Assert.That(MemoryMarshal.TryGetArray(identifier.Memory, out ArraySegment<byte> segment), Is.True);
            return segment.Array!;
        }

        private static ServiceMessageContext CreateContext()
        {
            return ServiceMessageContext.Create(NUnitTelemetryContext.Create());
        }
    }
}
