// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Numerics;
using System.Text;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.Encoders
{
    /// <summary>
    /// Tests the translation of namespace and server indexes in ExtensionObject bodies that are
    /// not decoded.
    /// </summary>
    [TestFixture]
    [Category("Encoder")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class IndexMappingTests
    {
        private const string Uri = "urn:indexmapping:test";
        private const string InnerUri = "urn:indexmapping:inner";

        /// <summary>
        /// The mappings for the messages of <see cref="CreatePeerContext"/>, which has the
        /// namespaces 1 and 2 as 2 and 1.
        /// </summary>
        private static readonly ushort[] s_namespaces = [0, 2, 1];
        private static readonly ushort[] s_servers = [0, 3];

        /// <summary>
        /// The mappings for a peer that has the first namespace only, with the same index.
        /// </summary>
        private static readonly ushort[] s_firstNamespace = [0, 1];
        private static readonly ushort[] s_sameNamespaces = [0, 1, 2, 3];
        private static readonly ushort[] s_noServers = [0];

        private static readonly bool[] s_firstUsed = [true, true, false, false];
        private static readonly bool[] s_secondUsed = [true, false, true, false];
        private static readonly bool[] s_twoUsed = [true, true, true, false];
        private static readonly bool[] s_lastUsed = [true, false, false, true];

        private static readonly NodeId s_peerNode = new("node", 1);
        private static readonly NodeId s_node = new("node", 2);

        public static IEnumerable<TestCaseData> Mappings()
        {
            yield return new TestCaseData(null, 3, false);
            yield return new TestCaseData(Array.Empty<ushort>(), 0, false);
            yield return new TestCaseData(Array.Empty<ushort>(), 1, true);
            yield return new TestCaseData(new ushort[] { 0, 1, 2 }, 2, false);
            yield return new TestCaseData(new ushort[] { 0, 1, 2 }, 3, false);
            yield return new TestCaseData(new ushort[] { 0, 1, 2 }, 4, true);
            yield return new TestCaseData(new ushort[] { 0, 2, 1 }, 3, true);
            yield return new TestCaseData(new ushort[] { 0, 1, ushort.MaxValue }, 2, true);
        }

        [TestCaseSource(nameof(Mappings))]
        public void ChangesIndexesFindsAnIndexThatIsNotKept(ushort[]? mapping, int count, bool expected)
        {
            Assert.That(IndexMapping.ChangesIndexes(mapping, count), Is.EqualTo(expected));
        }

        /// <summary>
        /// An index is mapped to the context first, and from there to the message.
        /// </summary>
        [TestCase(null, null, 3, false)]
        [TestCase(new ushort[] { 0, 1 }, null, 2, false)]
        [TestCase(new ushort[] { 0, 1 }, null, 3, true)]
        [TestCase(null, new ushort[] { 0, 1 }, 2, false)]
        [TestCase(null, new ushort[] { 0, 1 }, 3, true)]
        [TestCase(null, new ushort[] { 0, 2, 1 }, 3, true)]
        [TestCase(new ushort[] { 0, 1 }, new ushort[] { 0, 2, 1 }, 3, true)]
        [TestCase(new ushort[] { 0, 2, 1 }, new ushort[] { 0, 2, 1 }, 3, false)]
        [TestCase(new ushort[] { 0, 1, 2 }, new ushort[] { 0 }, 3, false)]
        [TestCase(new ushort[] { 0, 1 }, new ushort[] { 0, 1, ushort.MaxValue }, 2, false)]
        [TestCase(new ushort[] { 0, 1 }, new ushort[] { 0, 1, 2 }, 3, true)]
        [TestCase(new ushort[] { 0, 1 }, new ushort[] { 0, 1 }, 3, true)]
        [TestCase(new ushort[] { 0, ushort.MaxValue }, new ushort[] { 0, 1 }, 2, true)]
        public void ChangesIndexesFindsAnIndexThatIsWrittenAsAnother(
            ushort[]? mapping,
            ushort[]? written,
            int count,
            bool expected)
        {
            Assert.That(IndexMapping.ChangesIndexes(mapping, written, count), Is.EqualTo(expected));
        }

        [TestCase("{\"A\":\"ns=1;i=2\"}", true)]
        [TestCase("[\"svr=1;i=2\"]", true)]
        [TestCase("[\"svu=urn:x;ns=2;i=2\"]", true)]
        [TestCase("\"2:Name\"", true)]
        [TestCase("{\"A\":[{\"B\":{\"C\":\"12:Name\"}}]}", true)]
        [TestCase("{\"A\":\"\\u006es=1;i=2\"}", true)]
        [TestCase("{\"A\":{\"UaTypeId\":\"i=1\",\"UaEncoding\":1,\"UaBody\":\"AQ==\"}}", true)]
        [TestCase("{\"A\":\"i=2\",\"B\":\"nsu=urn:x;s=ns=1\",\"C\":\"nsu=urn:x;Name\"}", false)]
        [TestCase("{\"A\":\"svu=urn:x;nsu=urn:y;i=2\"}", false)]
        [TestCase("{\"A\":\"Name\",\"B\":12,\"C\":null,\"D\":true,\"E\":\"12\",\"F\":\":\",\"G\":\"\"}", false)]
        [TestCase("{\"A\":\"2026-12-28T12:00:00Z\"}", false)]
        [TestCase("{\"A\":{\"UaTypeId\":\"ns=1;i=1\",\"UaEncoding\":0,\"B\":1}}", true)]
        [TestCase("{\"A\":{\"UaTypeId\":\"i=1\",\"UaEncoding\":\"1\",\"UaBody\":\"AQ==\"}}", true)]
        [TestCase("{\"A\":{\"UaTypeId\":\"i=1\",\"UaEncoding\":3,\"B\":\"ns=1;i=1\"}}", true)]
        [TestCase("{\"A\":{\"UaTypeId\":\"i=1\",\"UaEncoding\":0,\"B\":1},\"UaEncoding\":3}", false)]
        [TestCase("{\"A\":", false)]
        [TestCase("no json", false)]
        public void MayHaveIndexesFindsTextThatLooksLikeAnIndex(string json, bool expected)
        {
            Assert.That(IndexMapping.MayHaveIndexes(json), Is.EqualTo(expected));
        }

        /// <summary>
        /// A body in every encoding, in a message in every encoding, gets the indexes of the
        /// context when it is decoded, however late that is.
        /// </summary>
        [Test]
        public void ABodyKeepsHowToTranslateItsIndexes(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            ServiceMessageContext context = CreateContext();
            var sent = new Sample { Node = s_peerNode, Inner = Encoded(body, s_peerNode, context) };

            Sample received = Transfer(sent, message, context, keep: true);

            Assert.That(received.Node, Is.EqualTo(s_node));
            Assert.That(received.Inner.HasOtherIndexesThan(context), Is.True);
            Assert.That(received.Inner.Encoding, Is.EqualTo(body));
            Assert.That(received.Inner.TryGetValue(out IEncodeable? _, context), Is.False);

            context.Factory.AddEncodeableType(typeof(InnerSample));
            Assert.That(received.Inner.TryGetValue(out InnerSample? inner, context), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(s_node));
        }

        /// <summary>
        /// So does JSON text, if there is an index in it.
        /// </summary>
        [TestCase("ns=1;s=node", true)]
        [TestCase("nsu=" + InnerUri + ";s=node", false)]
        public void AJsonBodyKeepsHowToTranslateItsIndexes(string node, bool isMapped)
        {
            ServiceMessageContext context = CreateContext();
            var sent = new Sample
            {
                Node = s_peerNode,
                Inner = new ExtensionObject(new InnerSample().TypeId, "{\"Node\":\"" + node + "\"}")
            };

            Sample received = Transfer(sent, EncodingType.Json, context, keep: true);

            Assert.That(received.Inner.HasOtherIndexesThan(context), Is.EqualTo(isMapped));
            Assert.That(received.Inner.Encoding, Is.EqualTo(ExtensionObjectEncoding.Json));
            context.Factory.AddEncodeableType(typeof(InnerSample));
            Assert.That(received.Inner.TryGetValue(out InnerSample? inner, context), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(s_node));
        }

        /// <summary>
        /// The UaTypeId in the text of a JSON body is mapped whether or not the type is known, so an
        /// index in it is no reason to refuse to write the body. A server index cannot be written.
        /// </summary>
        [TestCase("ns=1;i=987654", "\"Count\":1", false)]
        [TestCase("ns=1;i=987654", "\"UaEncoding\":0,\"Count\":1", false)]
        [TestCase("ns=1;i=987654", "\"UaEncoding\":3,\"UaBody\":{\"Count\":1}", false)]
        [TestCase("ns=1;i=987654", "\"UaEncoding\":3,\"UaBody\":{\"Node\":\"ns=1;i=5\"}", true)]
        [TestCase("ns=1;i=987654", "\"Count\":1,\"Node\":\"ns=1;i=5\"", true)]
        [TestCase("ns=1;i=987654", "\"Inner\":{\"UaTypeId\":\"ns=1;i=5\",\"Count\":1}", true)]
        [TestCase("ns=1;i=987654", "\"Inner\":{\"UaTypeId\":\"i=5\",\"UaEncoding\":1,\"UaBody\":\"AQID\"}", true)]
        [TestCase("svr=1;ns=1;i=987654", "\"Count\":1", true)]
        public void TheTypeIdOfAJsonBodyIsNoIndexInIt(string typeId, string fields, bool hasIndexes)
        {
            ServiceMessageContext context = CreateContext();
            string json = "{\"UaTypeId\":\"" + typeId + "\"," + fields + "}";
            var received = new Sample();
            using (var decoder = new JsonDecoder("{\"Inner\":" + json + "}", context))
            {
                decoder.SetIndexMappings(s_namespaces, s_servers, keepWithBodies: true);
                received.Decode(decoder);
            }

            Assert.That(received.Inner.TypeId.InnerNodeId.TryGetValue(out uint id) ? id : 0, Is.EqualTo(987654u));
            Assert.That(received.Inner.TryGetAsJson(out string? kept), Is.True);
            Assert.That(json, Does.Contain(kept));
            Assert.That(received.Inner.HasOtherIndexesThan(context), Is.EqualTo(hasIndexes));
            context.NamespaceUris.Append("urn:indexmapping:new");
            Assert.That(received.Inner.HasOtherIndexesThan(context), Is.EqualTo(hasIndexes));

            if (hasIndexes)
            {
                ServiceResultException exception = Assert.Throws<ServiceResultException>(
                    () => WriteFieldsAsJson(received, context))!;
                Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
                return;
            }
            Assert.That(FindIndexes(received.Inner, context), Is.EqualTo(s_secondUsed));
            string message = Encoding.UTF8.GetString(WriteFieldsAsJson(received, context));
            Assert.That(message, Does.Contain("\"UaTypeId\":\"nsu=" + InnerUri + ";i=987654\""));
            Assert.That(message, Does.Contain("\"Count\":1"));
            Assert.That(message, Does.Not.Contain("ns=1"));
        }

        /// <summary>
        /// Only a decoder that was told to keeps the mappings. A Server stores what it receives and
        /// has to be able to send it to others, so its decoder refuses a body with other indexes.
        /// </summary>
        [Test]
        public void ABodyIsRefusedUnlessTheMappingsAreKept(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            ServiceMessageContext context = CreateContext();
            var sent = new Sample
            {
                Node = s_peerNode,
                Inner = Encoded(body, s_peerNode, context)
            };

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => Transfer(sent, message, context, keep: false))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadDataTypeIdUnknown));

            // the type need not be known if the indexes are the same
            Sample received = Transfer(
                sent, message, context, keep: false, CreateContext(), s_sameNamespaces, s_noServers);
            Assert.That(received.Inner.HasOtherIndexesThan(context), Is.False);
            Assert.That(received.Inner, Is.EqualTo(sent.Inner));

            context.Factory.AddEncodeableType(typeof(InnerSample));
            received = Transfer(sent, message, context, keep: false);
            Assert.That(received.Inner.TryGetValue(out InnerSample? inner), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(s_node));
        }

        /// <summary>
        /// A body whose indexes are all those of the context can be sent as it is. That is so until
        /// the context gets more of them.
        /// </summary>
        [Test]
        public void ABodyWithTheIndexesOfTheContextIsEncodedAsItIs(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            ServiceMessageContext context = CreateContext();
            var sent = new Sample { Node = s_node, Inner = Encoded(body, s_node, context) };

            Sample received = Transfer(
                sent, message, context, keep: true, CreateContext(), s_sameNamespaces, s_noServers);

            Assert.That(received.Inner.HasOtherIndexesThan(context), Is.False);
            Assert.That(received.Inner.GetHashCode(), Is.EqualTo(sent.Inner.GetHashCode()));
            Assert.That(
                Decode(Encode(received, message, context), message, context).Inner,
                Is.EqualTo(sent.Inner));

            context.NamespaceUris.Append("urn:indexmapping:new");
            Assert.That(received.Inner.HasOtherIndexesThan(context), Is.True);
            Assert.That(received.Inner, Is.Not.EqualTo(sent.Inner));
            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => Encode(received, message, context))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
        }

        /// <summary>
        /// An index the peer does not define never becomes one of the context, also if all the
        /// indexes the peer defines are the same. It makes no difference when the body is decoded.
        /// </summary>
        [Test]
        public void AnIndexBeyondTheMappingsStaysUnknownInABody(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body,
            [Values] bool isTypeKnown)
        {
            ServiceMessageContext context = CreateContext();
            if (isTypeKnown)
            {
                context.Factory.AddEncodeableType(typeof(InnerSample));
            }
            var sent = new Sample { Node = s_peerNode, Inner = Encoded(body, s_node, context) };

            Sample received = Transfer(
                sent, message, context, keep: true, CreateContext(Uri), s_firstNamespace, s_noServers);

            Assert.That(received.Node, Is.EqualTo(s_peerNode));
            if (!isTypeKnown)
            {
                Assert.That(received.Inner.HasOtherIndexesThan(context), Is.True);
                context.Factory.AddEncodeableType(typeof(InnerSample));
            }
            Assert.That(received.Inner.TryGetValue(out InnerSample? inner, context), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(new NodeId("node", IndexMapping.Unknown)));
        }

        /// <summary>
        /// The same when a value is written with the indexes of a peer.
        /// </summary>
        [Test]
        public void WriteFieldsTranslatesAnIndexBeyondTheMappingsInABody(
            [Values(EncodingType.Binary, EncodingType.Json)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            ServiceMessageContext context = CreateContext();
            var value = new Sample
            {
                Node = s_node,
                Inner = Encoded(body, new NodeId("node", 9), context)
            };

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => WriteFields(value, message, context))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));

            context.Factory.AddEncodeableType(typeof(InnerSample));
            Sample received = Decode(WriteFields(value, message, context), message, context);
            Assert.That(received.Node, Is.EqualTo(s_node));
            Assert.That(received.Inner.TryGetValue(out InnerSample? inner, context), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(new NodeId("node", IndexMapping.Unknown)));

            static byte[] WriteFields(Sample value, EncodingType message, ServiceMessageContext context)
            {
                if (message == EncodingType.Binary)
                {
                    using var binary = new BinaryEncoder(context);
                    binary.WriteFields(value, context, s_sameNamespaces, s_noServers);
                    return binary.CloseAndReturnBuffer()!;
                }
                return WriteFieldsAsJson(value, context);
            }
        }

        /// <summary>
        /// A body that a policy retains has the indexes of its origin. It is refused if they would
        /// have to change, and never written with indexes that mean something else.
        /// </summary>
        /// <remarks>
        /// That is also so for an index without a meaning. With a mapping the message refers to
        /// tables that can have it, whatever the size of those of the context is.
        /// </remarks>
        [Test]
        public void ARetainedBodyIsOnlyWrittenWithItsOwnIndexes(
            [Values(EncodingType.Binary, EncodingType.Json)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body,
            [Values] RetainedTables tables)
        {
            ServiceMessageContext context = CreateContext();
            context.ServerUris.Append("urn:indexmapping:server");
            context.ServerUris.Append("urn:indexmapping:remote");
            context.Factory.AddEncodeableType(typeof(InnerSample));
            byte[] sent = Encode(
                new Sample { Node = s_node, Inner = Encoded(body, s_node, context) }, message, context);
            context.ExtensionObjectCapturePolicy = new RetainingPolicy
            {
                Namespaces = tables == RetainedTables.FewerNamespaces ? 3 : 4,
                Servers = tables == RetainedTables.FewerServers ? 1 : 2
            };
            Sample retained = Decode(sent, message, context);
            context.ExtensionObjectCapturePolicy = null;
            Assert.That(retained.Inner.CapturePolicy, Is.Not.Null);
            ushort[]? mapping = tables switch
            {
                RetainedTables.Mapped => s_namespaces,
                RetainedTables.MappedToTheSame => s_sameNamespaces,
                _ => null
            };

            if (tables != RetainedTables.Same)
            {
                ServiceResultException exception = Assert.Throws<ServiceResultException>(() => Write())!;
                Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
                return;
            }
            Sample received = Decode(Write(), message, context);
            Assert.That(received.Inner.TryGetValue(out InnerSample? inner, context), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(s_node));

            byte[] Write()
            {
                ushort[]? servers = mapping == null ? null : s_noServers;
                if (message == EncodingType.Binary)
                {
                    using var binary = new BinaryEncoder(context);
                    binary.WriteFields(retained, context, mapping, servers, 4, 2);
                    return binary.CloseAndReturnBuffer()!;
                }
                using var stream = new MemoryStream();
                using (var json = new JsonEncoder(stream, context, JsonEncoderOptions.Compact))
                {
                    json.WriteFields(retained, context, mapping, servers, 4, 2);
                }
                return stream.ToArray();
            }
        }

        /// <summary>
        /// Only the application resolves a body that a policy retains. An encoder writes it as it
        /// is, also if it could decode it, and does not look for the indexes in it.
        /// </summary>
        [Test]
        public void ARetainedBodyIsNotDecodedByAnEncoder(
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            ServiceMessageContext context = CreateContext();
            context.Factory.AddEncodeableType(typeof(InnerSample));
            byte[] sent = Encode(
                new Sample { Node = s_node, Inner = Encoded(body, s_node, context) }, EncodingType.Json, context);
            context.ExtensionObjectCapturePolicy = new RetainingPolicy();
            Sample retained = Decode(sent, EncodingType.Json, context);
            Assert.That(retained.Inner.CapturePolicy, Is.Not.Null);

            using var stream = new MemoryStream();
            using (var json = new JsonEncoder(stream, context, JsonEncoderOptions.Compact))
            {
                json.WriteFields(retained, context, namespaceMappings: null, serverMappings: null);
            }
            string message = Encoding.UTF8.GetString(stream.ToArray());

            Assert.That(message, Does.Contain("\"UaEncoding\":" + (int)body));
            Assert.That(message, Does.Contain("\"UaBody\":"));
            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => FindIndexes(retained.Inner, context))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
        }

        /// <summary>
        /// The type of a structure in a body can only have an index as well. One that the caller did
        /// not define never becomes the type that gets the index before the value is written.
        /// </summary>
        [Test]
        public void ATypeInABodyThatIsDefinedLaterStaysUnknown(
            [Values(EncodingType.Binary, EncodingType.Json)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body,
            [Values] bool isDefined)
        {
            ServiceMessageContext author = CreateContext(Uri, InnerUri);
            ExtensionObject outer = EncodedWithLaterSample(body, author);
            ServiceMessageContext context = CreateContext(Uri);
            context.Factory.AddEncodeableType(typeof(Sample));
            context.Factory.AddEncodeableType(typeof(LaterSample));
            context.NamespaceUris.Append(InnerUri);
            var value = new Sample { Node = new NodeId("node", 1), Inner = outer };

            if (!isDefined)
            {
                ServiceResultException exception = Assert.Throws<ServiceResultException>(() => Write(2))!;
                Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
                return;
            }
            Sample received = Decode(Write(3), message, context);
            Assert.That(received.Inner.TryGetValue(out Sample? sample, context), Is.True);
            Assert.That(sample!.Inner.TryGetValue(out LaterSample? _, context), Is.True);

            byte[] Write(int definedNamespaces)
            {
                ushort[] namespaces = [0, 1, 2];
                if (message == EncodingType.Binary)
                {
                    using var binary = new BinaryEncoder(context);
                    binary.WriteFields(value, context, namespaces, s_noServers, definedNamespaces, 1);
                    return binary.CloseAndReturnBuffer()!;
                }
                using var stream = new MemoryStream();
                using (var json = new JsonEncoder(stream, context, JsonEncoderOptions.Compact))
                {
                    json.WriteFields(value, context, namespaces, s_noServers, definedNamespaces, 1);
                }
                return stream.ToArray();
            }
        }

        /// <summary>
        /// The indexes in a body are those of the context it was received with. Another context can
        /// have as many URIs, but others at the same indexes.
        /// </summary>
        [Test]
        public void ABodyKeepsItsMeaningInAnotherContext(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            ServiceMessageContext origin = CreateContext();
            var sent = new Sample { Node = s_node, Inner = Encoded(body, s_node, origin) };
            ExtensionObject received = Transfer(
                sent, message, origin, keep: true, CreateContext(), s_sameNamespaces, s_noServers).Inner;
            var forwarded = new Sample { Inner = received };

            // the same tables: nothing is to translate
            Assert.That(received.HasOtherIndexesThan(CreateContext()), Is.False);
            Assert.That(
                Decode(Encode(forwarded, message, CreateContext()), message, CreateContext()).Inner,
                Is.EqualTo(sent.Inner));

            // the same URIs in another order
            ServiceMessageContext other = CreateContext(InnerUri, "urn:indexmapping:last", Uri);
            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => Encode(forwarded, message, other))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
            other.Factory.AddEncodeableType(typeof(InnerSample));
            Assert.That(received.TryGetValue(out InnerSample? inner, other), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(new NodeId("node", 1)));
            Sample decoded = Decode(Encode(forwarded, message, other), message, other);
            Assert.That(decoded.Inner.TryGetValue(out inner, other), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(new NodeId("node", 1)));

            // a URI is missing, so an index of the body can have no meaning
            other = CreateContext(Uri, "urn:indexmapping:x", "urn:indexmapping:y");
            other.Factory.AddEncodeableType(typeof(InnerSample));
            Assert.That(received.TryGetValue(out inner, other), Is.False);
            exception = Assert.Throws<ServiceResultException>(() => Encode(forwarded, message, other))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));

            // the context itself gets other tables
            origin.Factory.AddEncodeableType(typeof(InnerSample));
            origin.NamespaceUris.Update(
                [Opc.Ua.Types.Namespaces.OpcUa, "urn:indexmapping:last", Uri, InnerUri]);
            Assert.That(received.TryGetValue(out inner, origin), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(new NodeId("node", 3)));
        }

        /// <summary>
        /// The indexes of a body can be those of a context, but not of the one it was received
        /// with. The body needs no translation then, and its type need not be known.
        /// </summary>
        [Test]
        public void ABodyWithTheIndexesOfAnotherContextIsEncodedAsItIs(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            var sent = new Sample { Inner = Encoded(body, s_peerNode, CreateContext(InnerUri, Uri)) };
            ExtensionObject received = Transfer(
                sent, message, CreateContext(), keep: true, CreateContext(InnerUri, Uri), s_namespaces, s_noServers)
                .Inner;
            Assert.That(received.HasOtherIndexesThan(CreateContext()), Is.True);

            ServiceMessageContext other = CreateContext(InnerUri, Uri);
            Assert.That(received.HasOtherIndexesThan(other), Is.False);
            Assert.That(
                Decode(Encode(new Sample { Inner = received }, message, other), message, other).Inner,
                Is.EqualTo(sent.Inner));
        }

        /// <summary>
        /// The indexes in a message are those of the tables the encoder maps to, also in a body
        /// that has the indexes of the context.
        /// </summary>
        [Test]
        public void ABodyIsWrittenWithTheIndexesTheEncoderMapsTo(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            ServiceMessageContext context = CreateContext();
            ServiceMessageContext target = CreateContext(InnerUri, Uri);
            ExtensionObject received = Transfer(
                new Sample { Inner = Encoded(body, s_node, context) },
                message, context, keep: true, CreateContext(), s_sameNamespaces, s_noServers).Inner;
            var forwarded = new Sample { Inner = received };

            // the type is not known, so the indexes cannot be translated
            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => Encode(forwarded, message, context, target.NamespaceUris))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));

            // the same tables change nothing
            Assert.That(
                Decode(Encode(forwarded, message, context, CreateContext().NamespaceUris), message, context).Inner,
                Is.EqualTo(Encoded(body, s_node, context)));

            context.Factory.AddEncodeableType(typeof(InnerSample));
            target.Factory.AddEncodeableType(typeof(InnerSample));
            Sample decoded = Decode(Encode(forwarded, message, context, target.NamespaceUris), message, target);
            Assert.That(decoded.Inner.TryGetValue(out InnerSample? inner, target), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(s_peerNode));
        }

        /// <summary>
        /// An encoder that maps to the tables a body came from needs no type to write the body.
        /// </summary>
        [Test]
        public void ABodyIsWrittenAsItIsToTheTablesItCameFrom(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            ServiceMessageContext context = CreateContext();
            ServiceMessageContext peer = CreateContext(InnerUri, Uri);
            var sent = new Sample { Inner = Encoded(body, s_peerNode, peer) };
            Sample received = Transfer(sent, message, context, keep: true, peer, s_namespaces, s_noServers);

            Sample returned = Decode(Encode(received, message, context, peer.NamespaceUris), message, peer);

            Assert.That(returned.Inner, Is.EqualTo(sent.Inner));
        }

        /// <summary>
        /// The tables an encoder maps to can have URIs that the context does not have. An index
        /// that has no meaning in a body must not get one of them.
        /// </summary>
        [Test]
        public void AnIndexThatOnlyTheWrittenTablesHaveStaysUnknown(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body,
            [Values] bool isServer)
        {
            const string server = "urn:indexmapping:server";
            ServiceMessageContext context = CreateContext(Uri, InnerUri);
            context.ServerUris.Append(server);
            ServiceMessageContext target = isServer ? CreateContext(Uri, InnerUri) : CreateContext();
            var servers = new StringTable(isServer ? [server, "urn:indexmapping:remote"] : [server]);
            ExtensionObject received = Transfer(
                new Sample { Inner = Encoded(body, new NodeId("node", 3), context) },
                message, context, keep: true, CreateContext(Uri, InnerUri), [0, 1, 2], s_noServers).Inner;
            var forwarded = new Sample { Inner = received };
            Assert.That(received.HasOtherIndexesThan(context), Is.False);

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => Encode(forwarded, message, context, target.NamespaceUris, servers))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));

            context.Factory.AddEncodeableType(typeof(InnerSample));
            target.Factory.AddEncodeableType(typeof(InnerSample));
            Sample decoded = Decode(
                Encode(forwarded, message, context, target.NamespaceUris, servers), message, target);
            Assert.That(decoded.Inner.TryGetValue(out InnerSample? inner, target), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(new NodeId("node", ushort.MaxValue)));
        }

        /// <summary>
        /// A field that can only have one type is decoded at once, whatever the encoding of the
        /// structure in it is: it cannot keep a body.
        /// </summary>
        [Test]
        public void AFieldOfOneTypeIsDecodedAtOnce(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            ServiceMessageContext context = CreateContext();
            context.Factory.AddEncodeableType(typeof(InnerSample));
            var sent = new TypedSample { Raw = Encoded(body, s_peerNode, context) };

            TypedSample received = Transfer(
                sent, message, context, keep: true, CreatePeerContext(), s_namespaces, s_servers);

            Assert.That(received.Inner?.Node, Is.EqualTo(s_node));
            Assert.That(received.Items.Count, Is.EqualTo(1));
            Assert.That(received.Items[0]?.Node, Is.EqualTo(s_node));
        }

        /// <summary>
        /// A field that can only have one type cannot keep a body of another one. The value is lost
        /// if the message is decoded without it, so it is not decoded at all.
        /// </summary>
        [Test]
        public void AFieldOfOneTypeDoesNotLoseABody(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body,
            [Values] TypedField field,
            [Values] bool isKnown)
        {
            ServiceMessageContext context = CreateContext();
            if (isKnown)
            {
                // the body is of this type, which is not that of the field
                context.Factory.AddEncodeableType(typeof(InnerSample));
            }
            ExtensionObject raw = Encoded(body, s_peerNode, context);

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => Transfer(
                    new OtherTypedSample { Raw = raw, Field = field },
                    message, context, keep: true, CreatePeerContext(), s_namespaces, s_servers))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        /// <summary>
        /// A JSON body, which only a JSON message can have, is not lost either.
        /// </summary>
        [Test]
        public void AJsonFieldOfOneTypeDoesNotLoseABody([Values] TypedField field, [Values] bool isKnown)
        {
            ServiceMessageContext context = CreateContext();
            if (isKnown)
            {
                context.Factory.AddEncodeableType(typeof(InnerSample));
            }
            ExtensionObject raw = Encoded(ExtensionObjectEncoding.Json, s_peerNode, context);

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => Transfer(
                    new OtherTypedSample { Raw = raw, Field = field },
                    EncodingType.Json, context, keep: true, CreatePeerContext(), s_namespaces, s_servers))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        /// <summary>
        /// A field without a value has none to lose.
        /// </summary>
        [Test]
        public void AFieldOfOneTypeCanBeNull(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message)
        {
            ServiceMessageContext context = CreateContext();

            TypedSample received = Transfer(
                new TypedSample(), message, context, keep: true, CreatePeerContext(), s_namespaces, s_servers);

            Assert.That(received.Inner, Is.Null);
            Assert.That(received.Items.Count, Is.EqualTo(1));
            Assert.That(received.Items[0], Is.Null);
        }

        /// <summary>
        /// A structure with such a field stays encoded. It is not decoded, and not sent, with the
        /// field missing. A binary message is refused if the decoder may not recover.
        /// </summary>
        [Test]
        public void AStructureThatWouldLoseABodyStaysEncoded(
            [Values(EncodingType.Binary, EncodingType.Json)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body,
            [Values] bool canRecover)
        {
            ServiceMessageContext context = CreateContext();
            context.MaxDecoderRecoveries = canRecover ? 1 : 0;
            context.Factory.AddEncodeableType(typeof(TypedSample));
            var typed = new TypedSample { Raw = Encoded(body, s_peerNode, context) };
            var sent = new ExtensionObject(
                typed.BinaryEncodingId,
                ByteString.From(Encode(typed, EncodingType.Binary, CreatePeerContext())));
            if (message == EncodingType.Binary && !canRecover)
            {
                ServiceResultException error = Assert.Throws<ServiceResultException>(
                    () => Transfer(new Sample { Inner = sent }, message, context, keep: true))!;
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
                return;
            }

            Sample received = Transfer(new Sample { Inner = sent }, message, context, keep: true);

            Assert.That(received.Inner.Encoding, Is.EqualTo(ExtensionObjectEncoding.Binary));
            Assert.That(received.Inner.TryGetValue(out TypedSample? _, context), Is.False);
            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => Encode(received, message, context))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));

            context.Factory.AddEncodeableType(typeof(InnerSample));
            Assert.That(received.Inner.TryGetValue(out TypedSample? decoded, context), Is.True);
            Assert.That(decoded!.Inner?.Node, Is.EqualTo(s_node));
        }

#if NET
        /// <summary>
        /// The tables can be long. A body with mappings needs no others when it is sent again.
        /// </summary>
        [Test]
        [NonParallelizable]
        public void ABodyWithMappingsIsWrittenWithoutOthers(
            [Values(EncodingType.Binary, EncodingType.Json)] EncodingType message)
        {
            const int count = 20_000;
            const int calls = 10;
            ServiceMessageContext context = CreateContext();
            for (int ii = context.NamespaceUris.Count; ii < count; ii++)
            {
                context.NamespaceUris.Append("urn:indexmapping:long:" + ii);
            }
            ushort[] same = IndexMapping.CreateIdentity(count);
            var sent = new Sample { Inner = Encoded(ExtensionObjectEncoding.Binary, s_node, context) };
            Sample received = Transfer(sent, message, context, keep: true, context, same, s_noServers);
            context.Factory.AddEncodeableType(typeof(InnerSample));
            Write();

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int ii = 0; ii < calls; ii++)
            {
                Write();
            }
            long allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / calls;

            Assert.That(allocated, Is.LessThan(count * sizeof(ushort)));

            void Write()
            {
                if (message == EncodingType.Binary)
                {
                    using var binary = new BinaryEncoder(context);
                    binary.WriteFields(received, context, same, s_noServers, count, 1);
                    return;
                }
                using var stream = new MemoryStream();
                using var json = new JsonEncoder(stream, context, JsonEncoderOptions.Compact);
                json.WriteFields(received, context, same, s_noServers, count, 1);
            }
        }
#endif

        /// <summary>
        /// A message whose indexes are translated is not retained, whatever the context asks for.
        /// </summary>
        [Test]
        public void ABodyWithMappingsIsNotRetained(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType message,
            [Values(ExtensionObjectEncoding.Binary, ExtensionObjectEncoding.Xml)] ExtensionObjectEncoding body)
        {
            ServiceMessageContext context = CreateContext();
            context.ExtensionObjectCapturePolicy = new RetainingPolicy();
            var value = new Sample { Node = s_peerNode, Inner = Encoded(body, s_peerNode, CreatePeerContext()) };

            Sample received = Transfer(value, message, context, keep: true);

            Assert.That(received.Inner.CapturePolicy, Is.Null);
            context.Factory.AddEncodeableType(typeof(InnerSample));
            Assert.That(received.Inner.TryGetValue(out InnerSample? inner, context), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(s_node));
        }

        /// <summary>
        /// A namespace URI in a JSON body that the context does not know is appended when the body
        /// is decoded, if the decoder of the message appends those it finds.
        /// </summary>
        [Test]
        public void AUriInAJsonBodyIsAppendedLater([Values] bool append, [Values] bool hasIndex, [Values] bool isNested)
        {
            const string newUri = "urn:indexmapping:new";
            ServiceMessageContext context = CreateContext();
            string json = hasIndex ? "{\"Other\":\"ns=1;i=1\"," : "{";
            json += "\"Node\":\"nsu=" + newUri + ";s=node\"}";
            if (isNested)
            {
                json = "{\"Inner\":{\"UaTypeId\":\"nsu=" + Uri + ";i=11\"," + json[1..] + "}";
            }
            var sent = new ExtensionObject(isNested ? new Sample().TypeId : new InnerSample().TypeId, json);
            byte[] message = Encode(
                new Sample { Node = s_peerNode, Inner = sent }, EncodingType.Json, CreatePeerContext());
            var received = new Sample();
            using (var decoder = new JsonDecoder(
                Encoding.UTF8.GetString(message),
                context,
                new JsonDecoderOptions { UpdateNamespaceTable = append }))
            {
                decoder.SetIndexMappings(s_namespaces, s_servers, keepWithBodies: true);
                received.Decode(decoder);
            }
            Assert.That(received.Inner.HasOtherIndexesThan(context), Is.EqualTo(hasIndex));
            Assert.That(context.NamespaceUris.GetIndex(newUri), Is.Negative);

            ExtensionObject body = received.Inner;
            if (isNested)
            {
                context.Factory.AddEncodeableType(typeof(Sample));
                Assert.That(body.TryGetValue(out Sample? outer, context), Is.True);
                body = outer!.Inner;
                Assert.That(body.Encoding, Is.EqualTo(ExtensionObjectEncoding.Json));
                Assert.That(context.NamespaceUris.GetIndex(newUri), Is.Negative);
            }
            context.Factory.AddEncodeableType(typeof(InnerSample));
            Assert.That(body.TryGetValue(out InnerSample? inner, context), Is.True);

            int index = context.NamespaceUris.GetIndex(newUri);
            Assert.That(index, append ? Is.EqualTo(4) : Is.Negative);
            Assert.That(
                inner!.Node,
                append ? Is.EqualTo(new NodeId("node", 4)) : Is.Not.EqualTo(new NodeId("node", 4)));
        }

        /// <summary>
        /// A URI in a JSON body that the context does not know is written again when the indexes of
        /// the message are translated, also if the body is decoded for that.
        /// </summary>
        [Test]
        public void AnUnknownUriInAJsonBodyIsWrittenAgain([Values] bool hasIndex, [Values] bool isReceived)
        {
            const string node = "nsu=urn:indexmapping:new;s=node";
            ServiceMessageContext context = CreateContext();
            context.Factory.AddEncodeableType(typeof(Sample));
            context.Factory.AddEncodeableType(typeof(InnerSample));
            string json = "{\"Node\":\"" + node + "\"";
            if (hasIndex)
            {
                json += ",\"Inner\":{\"UaTypeId\":\"nsu=" + Uri + ";i=11\",\"Node\":\"ns=" +
                    (isReceived ? s_peerNode : s_node).NamespaceIndex + ";s=node\"}";
            }
            var body = new ExtensionObject(new Sample().TypeId, json + "}");
            if (isReceived)
            {
                body = body.WithIndexMappings(context, s_namespaces, s_servers, appendUris: true);
            }
            var value = new Sample { Node = s_node, Inner = body };

            // the tables have the URI only after the mappings were created
            Assert.That(FindIndexes(body, context), Is.EqualTo(hasIndex ? s_twoUsed : s_firstUsed));
            string message = Encoding.UTF8.GetString(WriteFieldsAsJson(value, context));

            Assert.That(message, Does.Contain("\"Node\":\"" + node + "\""));
            Assert.That(message, Does.Not.Contain("ns=" + IndexMapping.Unknown));
            if (hasIndex)
            {
                Assert.That(message, Does.Contain("\"Node\":\"nsu=" + InnerUri + ";s=node\"}"));
            }
        }

        /// <summary>
        /// A URI that a JSON body appends to the tables defines an index for this body only. One
        /// beyond the end of the tables stays unknown in the rest of the message. The namespace of
        /// a DataType is no index of the message.
        /// </summary>
        [Test]
        public void AnAppendedUriDefinesNoIndexOfTheRest()
        {
            const string newUri = "urn:indexmapping:new";
            ServiceMessageContext context = CreateContext();
            context.Factory.AddEncodeableType(typeof(InnerSample));
            var value = new Triple
            {
                // it is only decoded if it has an index
                First = new ExtensionObject(
                    new InnerSample().TypeId, "{\"Node\":\"nsu=" + newUri + ";s=node\",\"Other\":\"ns=1;i=1\"}"),
                Second = new ExtensionObject(new InnerSample { Node = new NodeId("node", 4), DataTypeUri = newUri }),
                Third = new ExpandedNodeId(new NodeId("node", 4), null, 1)
            };

            string message = Encoding.UTF8.GetString(WriteFieldsAsJson(value, context));

            Assert.That(context.NamespaceUris.GetIndex(newUri), Is.EqualTo(4));
            Assert.That(
                message,
                Is.EqualTo(
                    "{\"First\":{\"UaTypeId\":\"nsu=" + Uri + ";i=11\",\"Node\":\"nsu=" + newUri + ";s=node\"}," +
                    "\"Second\":{\"UaTypeId\":\"nsu=" + newUri + ";i=11\",\"Node\":\"ns=65535;s=node\"}," +
                    "\"Third\":\"svr=65535;ns=65535;s=node\"}"));
        }

        /// <summary>
        /// A value cannot use an index that its context got later. A type can, because it has a
        /// URI, but only if the message has an index for it.
        /// </summary>
        [Test]
        public void WriteFieldsKeepsAnIndexThatWasDefinedLaterUnknown(
            [Values(EncodingType.Binary, EncodingType.Json)] EncodingType message,
            [Values] bool hasMappings)
        {
            ServiceMessageContext context = CreateContext();
            context.ServerUris.Append("urn:indexmapping:server");
            context.ServerUris.Append("urn:indexmapping:later");
            context.Factory.AddEncodeableType(typeof(InnerSample));
            Sample Create(string typeUri)
            {
                return new Sample
                {
                    Node = new NodeId("node", 1),
                    Inner = new ExtensionObject(new InnerSample
                    {
                        Node = s_node,
                        DataTypeUri = typeUri,
                        OtherEncodingUri = typeUri
                    })
                };
            }

            Sample known = Decode(WriteFields(Create(Uri)), message, context);
            Assert.That(known.Node, Is.EqualTo(new NodeId("node", 1)));
            Assert.That(known.Inner.TryGetValue(out InnerSample? inner, context), Is.True);
            // without a mapping it stays an index that the message does not define
            Assert.That(
                inner!.Node,
                Is.EqualTo(message == EncodingType.Binary && !hasMappings
                    ? s_node
                    : new NodeId("node", IndexMapping.Unknown)));

            if (message == EncodingType.Binary && !hasMappings)
            {
                ServiceResultException exception = Assert.Throws<ServiceResultException>(
                    () => WriteFields(Create(InnerUri)))!;
                Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
                return;
            }
            Sample later = Decode(WriteFields(Create(InnerUri)), message, context);
            Assert.That(
                ExpandedNodeId.ToNodeId(later.Inner.TypeId, context.NamespaceUris).NamespaceIndex,
                Is.EqualTo(2));

            byte[] WriteFields(Sample value)
            {
                ushort[]? namespaces = hasMappings ? s_sameNamespaces : null;
                ushort[]? servers = hasMappings ? [0, 1] : null;
                if (message == EncodingType.Binary)
                {
                    using var binary = new BinaryEncoder(context);
                    binary.WriteFields(value, context, namespaces, servers, 2, 1);
                    return binary.CloseAndReturnBuffer()!;
                }
                using var stream = new MemoryStream();
                using (var json = new JsonEncoder(stream, context, JsonEncoderOptions.Compact))
                {
                    json.WriteFields(value, context, namespaces, servers, 2, 1);
                }
                return stream.ToArray();
            }
        }

        /// <summary>
        /// A JSON body needs a JSON message, whether the indexes are translated or not.
        /// </summary>
        [Test]
        public void AJsonBodyIsNotWrittenToABinaryMessage([Values] bool hasIndex, [Values] bool hasMappings)
        {
            ServiceMessageContext context = CreateContext();
            context.Factory.AddEncodeableType(typeof(InnerSample));
            var value = new Sample
            {
                Inner = new ExtensionObject(
                    new InnerSample().TypeId,
                    hasIndex ? "{\"Node\":\"ns=2;s=node\"}" : "{\"Node\":\"nsu=" + InnerUri + ";s=node\"}")
            };
            using var encoder = new BinaryEncoder(context);

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => encoder.WriteFields(
                    value, context, hasMappings ? s_namespaces : null, hasMappings ? s_servers : null))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
        }

        /// <summary>
        /// The unscaled value of a Decimal ends where its body does.
        /// </summary>
        [Test]
        public void ADecimalIsDecodedFromItsBody([Values] bool isMapped)
        {
            ServiceMessageContext context = CreateContext();
            context.Factory.AddEncodeableType(typeof(Decimal));
            var value = new Decimal(new BigInteger(-1234567890123456789L), 5);
            using var encoder = new BinaryEncoder(context);
            value.Encode(encoder);
            var body = new ExtensionObject(
                value.BinaryEncodingId, ByteString.From(encoder.CloseAndReturnBuffer()!));
            if (isMapped)
            {
                body = body.WithIndexMappings(context, s_namespaces, s_servers);
            }

            Assert.That(body.TryGetValue(out Decimal? decoded, context), Is.True);
            Assert.That(decoded, Is.EqualTo(value));
            Assert.That(body.WithDecodedBody(context), Is.EqualTo(new ExtensionObject(value)));
            Assert.That(() => FindIndexes(body, context), Throws.Nothing);
        }

        /// <summary>
        /// No encoder writes the indexes of the peer as if they were those of the context.
        /// </summary>
        [Test]
        public void AMappedBodyIsOnlyEncodedWithTheRightIndexes(
            [Values(EncodingType.Binary, EncodingType.Json, EncodingType.Xml)] EncodingType encoding,
            [Values] bool isJsonBody)
        {
            ServiceMessageContext context = CreateContext();
            ExtensionObject body = (isJsonBody
                ? new ExtensionObject(new InnerSample().TypeId, "{\"Node\":\"ns=1;s=node\"}")
                : Encoded(ExtensionObjectEncoding.Binary, s_peerNode, context))
                .WithIndexMappings(context, s_namespaces, s_servers);
            var value = new Sample { Node = s_node, Inner = body };

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => Encode(value, encoding, context))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));

            context.Factory.AddEncodeableType(typeof(InnerSample));
            Sample decoded = Decode(Encode(value, encoding, context), encoding, context);
            Assert.That(decoded.Inner.TryGetValue(out InnerSample? inner, context), Is.True);
            Assert.That(inner!.Node, Is.EqualTo(s_node));
        }

        /// <summary>
        /// The body of an XML value without an ExtensionObject around it is translated as well.
        /// </summary>
        [Test]
        public void AMappedBodyIsWrittenToXmlWithTheRightIndexes()
        {
            ServiceMessageContext context = CreateContext();
            context.Factory.AddEncodeableType(typeof(InnerSample));
            ExtensionObject body = Encoded(ExtensionObjectEncoding.Binary, s_peerNode, context)
                .WithIndexMappings(context, s_namespaces, s_servers);
            using var encoder = new XmlEncoder(context);
            encoder.WriteExtensionObjectBody(body);
            Assert.That(encoder.CloseAndReturnText(), Does.Contain("ns=2;s=node"));
        }

        [Test]
        public void AMappedBodyIsCopiedAndComparedWithItsMappings()
        {
            ServiceMessageContext context = CreateContext();
            ExtensionObject body = Encoded(ExtensionObjectEncoding.Binary, s_peerNode, context);
            ExtensionObject mapped = body.WithIndexMappings(context, s_namespaces, s_servers);
            ExpandedNodeId other = new InnerSample().TypeId;

            Assert.Multiple(() =>
            {
                Assert.That(mapped, Is.EqualTo(body.WithIndexMappings(context, [0, 2, 1], [0, 3])));
                Assert.That(mapped, Is.Not.EqualTo(body));
                Assert.That(body, Is.Not.EqualTo(mapped));
                Assert.That(mapped, Is.Not.EqualTo(body.WithIndexMappings(context, s_namespaces, null)));
                Assert.That(mapped, Is.Not.EqualTo(body.WithIndexMappings(context, null, s_servers)));
                // an index the shorter mapping does not have is unknown
                Assert.That(mapped, Is.Not.EqualTo(body.WithIndexMappings(context, [0, 2, 1, 3], s_servers)));
                Assert.That(body.WithIndexMappings(context, [0, 2, 1, 3], s_servers), Is.Not.EqualTo(mapped));
                Assert.That(mapped, Is.Not.EqualTo(body.WithIndexMappings(context, s_namespaces, [0, 3, 2])));
                Assert.That(
                    mapped,
                    Is.EqualTo(body.WithIndexMappings(context, [0, 2, 1, IndexMapping.Unknown], s_servers)));
                Assert.That(body.WithIndexMappings(context, s_sameNamespaces, s_noServers), Is.Not.EqualTo(body));
                Assert.That(
                    mapped.GetHashCode(),
                    Is.EqualTo(body.WithIndexMappings(context, [0, 2, 1], [0, 3]).GetHashCode()));
                Assert.That(mapped.WithTypeId(other).HasOtherIndexesThan(context), Is.True);
                Assert.That(mapped.WithTypeId(other).TypeId, Is.EqualTo(other));
                Assert.That(
                    mapped.TryGetAsBinary(out ByteString left) && body.TryGetAsBinary(out ByteString right) &&
                    left == right,
                    Is.True);
            });
        }

        /// <summary>
        /// Bodies are only equal if they are also equal after they were decoded.
        /// </summary>
        [Test]
        public void ABodyWithAnIndexOnlyOneMappingHasDiffers()
        {
            ServiceMessageContext context = CreateContext();
            context.Factory.AddEncodeableType(typeof(InnerSample));
            ExtensionObject body = Encoded(ExtensionObjectEncoding.Binary, new NodeId("node", 3), context);
            ExtensionObject before = body.WithIndexMappings(context, s_namespaces, s_servers);
            ExtensionObject after = body.WithIndexMappings(context, [0, 2, 1, 3], s_servers);

            Assert.That(before.TryGetValue(out InnerSample? unknown, context), Is.True);
            Assert.That(after.TryGetValue(out InnerSample? known, context), Is.True);
            Assert.That(unknown!.Node, Is.EqualTo(new NodeId("node", IndexMapping.Unknown)));
            Assert.That(known!.Node, Is.EqualTo(new NodeId("node", 3)));
            Assert.That(before, Is.Not.EqualTo(after));
        }

        /// <summary>
        /// There is nothing to translate in these.
        /// </summary>
        [Test]
        public void ABodyWithoutIndexesKeepsNoMappings([Values] bool isTypeKnown)
        {
            ServiceMessageContext context = CreateContext();
            if (isTypeKnown)
            {
                context.Factory.AddEncodeableType(typeof(InnerSample));
            }
            ExpandedNodeId typeId = new InnerSample().TypeId;
            foreach (ExtensionObject value in new ExtensionObject[]
            {
                ExtensionObject.Null,
                new(typeId),
                new(new InnerSample { Node = s_node }),
                new(typeId, "{\"Node\":\"nsu=" + Uri + ";s=node\"}")
            })
            {
                foreach (bool appendUris in new[] { false, true })
                {
                    ExtensionObject mapped = value.WithIndexMappings(context, s_namespaces, s_servers, appendUris);
                    Assert.That(mapped.HasOtherIndexesThan(context), Is.False);
                    Assert.That(mapped, Is.EqualTo(value));
                }
                Assert.That(value.WithDecodedBody(context), Is.EqualTo(value));
            }
        }

        /// <summary>
        /// The indexes are found in every body, also in one that only JSON can write.
        /// </summary>
        [Test]
        public void FindIndexesFindsTheIndexesInEveryBody()
        {
            ServiceMessageContext context = CreateContext();
            context.Factory.AddEncodeableType(typeof(InnerSample));

            foreach (ExtensionObjectEncoding encoding in new[]
            {
                ExtensionObjectEncoding.Binary,
                ExtensionObjectEncoding.Xml,
                ExtensionObjectEncoding.Json,
                ExtensionObjectEncoding.EncodeableObject
            })
            {
                bool[] used = FindIndexes(Encoded(encoding, s_node, context), context);
                // the structure is of a type in namespace 1
                Assert.That(used, Is.EqualTo(s_twoUsed), encoding.ToString());
            }

            // the type of the body is all there is to find
            Assert.That(
                FindIndexes(new ExtensionObject(new NodeId(77, 3), "{\"A\":1}"), context),
                Is.EqualTo(s_lastUsed));
        }

        /// <summary>
        /// JSON writes the DataType, whose namespace need not be that of the binary encoding.
        /// </summary>
        [Test]
        public void FindIndexesFindsTheNamespaceOfTheDataType()
        {
            ServiceMessageContext context = CreateContext();
            var value = new ExtensionObject(new InnerSample { OtherEncodingUri = InnerUri });

            Assert.That(FindIndexes(value, context), Is.EqualTo(s_twoUsed));

            // only the binary encoder needs the namespace of the binary encoding
            value = new ExtensionObject(new InnerSample { OtherEncodingUri = "urn:indexmapping:missing" });
            Assert.That(FindIndexes(value, context), Is.EqualTo(s_firstUsed));
        }

        [TestCase(ExtensionObjectEncoding.Binary)]
        [TestCase(ExtensionObjectEncoding.Xml)]
        [TestCase(ExtensionObjectEncoding.Json)]
        public void FindIndexesFailsForABodyItCannotDecode(ExtensionObjectEncoding encoding)
        {
            ServiceMessageContext context = CreateContext();
            ExtensionObject value = Encoded(encoding, s_node, context);

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => FindIndexes(value, context))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
        }

#if NET
        /// <summary>
        /// The pass that finds the indexes keeps nothing of what it writes.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public void FindIndexesDoesNotBufferTheValue(bool inBody)
        {
            const int size = 8 * 1024 * 1024;
            ServiceMessageContext context = CreateContext();
            context.MaxByteStringLength = size;
            var data = new InnerSample { Node = s_node, Data = ByteString.From(new byte[size]) };
            var value = new Sample
            {
                Node = s_node,
                Inner = inBody ? new ExtensionObject(data) : default,
                Data = inBody ? default : data.Data
            };
            bool[] namespaces = new bool[4];
            bool[] servers = new bool[1];

            // not measured a second time, because a buffer can come from a pool then
            long before = GC.GetAllocatedBytesForCurrentThread();
            BinaryEncoder.FindIndexes(value, context, namespaces, servers);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(namespaces[2], Is.True);
            Assert.That(allocated, Is.LessThan(size / 8));
        }
#endif

        private static byte[] WriteFieldsAsJson<T>(T value, ServiceMessageContext context) where T : IEncodeable
        {
            using var stream = new MemoryStream();
            using (var json = new JsonEncoder(stream, context, JsonEncoderOptions.Compact))
            {
                json.WriteFields(value, context, s_sameNamespaces, s_noServers);
            }
            return stream.ToArray();
        }

        private static bool[] FindIndexes(ExtensionObject value, IServiceMessageContext context)
        {
            bool[] namespaces = new bool[4];
            BinaryEncoder.FindIndexes(
                new Sample { Node = new NodeId(1), Inner = value },
                context,
                namespaces,
                new bool[1]);
            return namespaces;
        }

        private static ServiceMessageContext CreateContext()
        {
            return CreateContext(Uri, InnerUri, "urn:indexmapping:last");
        }

        private static ServiceMessageContext CreatePeerContext()
        {
            return CreateContext(InnerUri, Uri);
        }

        private static ServiceMessageContext CreateContext(params string[] namespaceUris)
        {
            var context = ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create());
            foreach (string uri in namespaceUris)
            {
                context.NamespaceUris.Append(uri);
            }
            return context;
        }

        /// <summary>
        /// Encodes a sample as a peer with other indexes does, and decodes the message.
        /// </summary>
        private static Sample Transfer(
            Sample value,
            EncodingType encoding,
            ServiceMessageContext context,
            bool keep)
        {
            return Transfer(value, encoding, context, keep, CreatePeerContext(), s_namespaces, s_servers);
        }

        private static T Transfer<T>(
            T value,
            EncodingType encoding,
            ServiceMessageContext context,
            bool keep,
            ServiceMessageContext peer,
            ushort[] namespaces,
            ushort[] servers) where T : IEncodeable, new()
        {
            byte[] message = Encode(value, encoding, peer);
            var received = new T();
            switch (encoding)
            {
                case EncodingType.Binary:
                    using (var decoder = new BinaryDecoder(message, context))
                    {
                        decoder.SetIndexMappings(namespaces, servers, keep);
                        received.Decode(decoder);
                    }
                    break;
                case EncodingType.Json:
                    using (var decoder = new JsonDecoder(Encoding.UTF8.GetString(message), context))
                    {
                        decoder.SetIndexMappings(namespaces, servers, keep);
                        received.Decode(decoder);
                    }
                    break;
                default:
                    return DecodeXml<T>(message, context, namespaces, servers, keep);
            }
            return received;
        }

        private static byte[] Encode<T>(
            T value,
            EncodingType encoding,
            ServiceMessageContext context,
            NamespaceTable? namespaceUris = null,
            StringTable? serverUris = null)
            where T : IEncodeable, new()
        {
            switch (encoding)
            {
                case EncodingType.Binary:
                    using (var encoder = new BinaryEncoder(context))
                    {
                        encoder.SetMappingTables(namespaceUris, serverUris);
                        value.Encode(encoder);
                        return encoder.CloseAndReturnBuffer()!;
                    }
                case EncodingType.Json:
                    using (var stream = new MemoryStream())
                    {
                        using (var encoder = new JsonEncoder(stream, context, JsonEncoderOptions.Compact))
                        {
                            encoder.SetMappingTables(namespaceUris, serverUris);
                            value.Encode(encoder);
                        }
                        return stream.ToArray();
                    }
                default:
                    using (var encoder = new XmlEncoder(context))
                    {
                        encoder.SetMappingTables(namespaceUris, serverUris);
                        encoder.PushNamespace(Uri);
                        encoder.WriteEncodeable("Sample", value);
                        encoder.PopNamespace();
                        return Encoding.UTF8.GetBytes(encoder.CloseAndReturnText()!);
                    }
            }
        }

        private static Sample Decode(byte[] message, EncodingType encoding, ServiceMessageContext context)
        {
            var received = new Sample();
            switch (encoding)
            {
                case EncodingType.Binary:
                    using (var decoder = new BinaryDecoder(message, context))
                    {
                        received.Decode(decoder);
                    }
                    return received;
                case EncodingType.Json:
                    using (var decoder = new JsonDecoder(Encoding.UTF8.GetString(message), context))
                    {
                        received.Decode(decoder);
                    }
                    return received;
                default:
                    return DecodeXml<Sample>(message, context, null, null, keep: false);
            }
        }

        private static T DecodeXml<T>(
            byte[] message,
            ServiceMessageContext context,
            ushort[]? namespaces,
            ushort[]? servers,
            bool keep) where T : IEncodeable, new()
        {
            using var decoder = new XmlDecoder(new MemoryStream(message), context);
            decoder.InheritDecodingState(
                namespaces,
                servers,
                nestingLevel: 0,
                recoveries: new DecoderRecoveries(),
                undefinedIndexesAreUnknown: namespaces != null,
                keepsMappingsWithBodies: keep);
            decoder.PushNamespace(Uri);
            T received = decoder.ReadEncodeable<T>("Sample");
            decoder.PopNamespace();
            return received;
        }

        /// <summary>
        /// Returns a structure as the body of an ExtensionObject.
        /// </summary>
        private static ExtensionObject Encoded(
            ExtensionObjectEncoding encoding,
            NodeId node,
            ServiceMessageContext context)
        {
            var sample = new InnerSample { Node = node };
            switch (encoding)
            {
                case ExtensionObjectEncoding.Json:
                    return new ExtensionObject(
                        sample.TypeId,
                        "{\"Node\":\"ns=" + node.NamespaceIndex + ";s=node\"}");
                case ExtensionObjectEncoding.Xml:
                    return new ExtensionObject(
                        sample.XmlEncodingId,
                        XmlElement.From(
                            "<InnerSample xmlns=\"" + Uri + "\"><Node><Identifier xmlns=\"" +
                            Namespaces.OpcUaXsd + "\">ns=" + node.NamespaceIndex +
                            ";s=node</Identifier></Node></InnerSample>"));
                case ExtensionObjectEncoding.Binary:
                    using (var encoder = new BinaryEncoder(context))
                    {
                        sample.Encode(encoder);
                        return new ExtensionObject(
                            sample.BinaryEncodingId,
                            ByteString.From(encoder.CloseAndReturnBuffer()!));
                    }
                default:
                    return new ExtensionObject(sample);
            }
        }

        /// <summary>
        /// The value of a message.
        /// </summary>
        public sealed class Sample : IEncodeable
        {
            public NodeId Node { get; set; }

            public ExtensionObject Inner { get; set; }

            public ByteString Data { get; set; }

            public ExpandedNodeId TypeId => new(1u, Uri);

            public ExpandedNodeId BinaryEncodingId => new(2u, Uri);

            public ExpandedNodeId XmlEncodingId => new(3u, Uri);

            public void Encode(IEncoder encoder)
            {
                encoder.PushNamespace(Uri);
                encoder.WriteNodeId("Node", Node);
                encoder.WriteExtensionObject("Inner", Inner);
                encoder.WriteByteString("Data", Data);
                encoder.PopNamespace();
            }

            public void Decode(IDecoder decoder)
            {
                decoder.PushNamespace(Uri);
                Node = decoder.ReadNodeId("Node");
                Inner = decoder.ReadExtensionObject("Inner");
                Data = decoder.ReadByteString("Data");
                decoder.PopNamespace();
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is Sample other && other.Node == Node && other.Inner == Inner;
            }

            public object Clone()
            {
                return new Sample { Node = Node, Inner = Inner, Data = Data };
            }
        }

        /// <summary>
        /// A structure whose type only the contexts know it is added to.
        /// </summary>
        public sealed class InnerSample : IEncodeable
        {
            public NodeId Node { get; set; }

            public ByteString Data { get; set; }

            /// <summary>
            /// The namespace of the binary encoding.
            /// </summary>
            public string OtherEncodingUri { get; set; } = Uri;

            /// <summary>
            /// The namespace of the DataType.
            /// </summary>
            public string DataTypeUri { get; set; } = Uri;

            public ExpandedNodeId TypeId => new(11u, DataTypeUri);

            public ExpandedNodeId BinaryEncodingId => new(12u, OtherEncodingUri);

            public ExpandedNodeId XmlEncodingId => new(13u, Uri);

            public void Encode(IEncoder encoder)
            {
                encoder.PushNamespace(Uri);
                encoder.WriteNodeId("Node", Node);
                encoder.WriteByteString("Data", Data);
                encoder.PopNamespace();
            }

            public void Decode(IDecoder decoder)
            {
                decoder.PushNamespace(Uri);
                Node = decoder.ReadNodeId("Node");
                Data = decoder.ReadByteString("Data");
                decoder.PopNamespace();
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is InnerSample other && other.Node == Node && other.Data == Data;
            }

            public object Clone()
            {
                return new InnerSample
                {
                    Node = Node,
                    Data = Data,
                    OtherEncodingUri = OtherEncodingUri,
                    DataTypeUri = DataTypeUri
                };
            }
        }

        /// <summary>
        /// Returns the body of a sample with a structure in the namespace 2.
        /// </summary>
        private static ExtensionObject EncodedWithLaterSample(
            ExtensionObjectEncoding encoding,
            ServiceMessageContext context)
        {
            var sample = new Sample
            {
                Node = new NodeId("node", 1),
                Inner = new ExtensionObject(new LaterSample())
            };
            if (encoding == ExtensionObjectEncoding.Binary)
            {
                return new ExtensionObject(
                    sample.BinaryEncodingId,
                    ByteString.From(Encode(sample, EncodingType.Binary, context)));
            }
            const string types = "xmlns=\"" + Namespaces.OpcUaXsd + "\"";
            return new ExtensionObject(
                sample.XmlEncodingId,
                XmlElement.From(
                    "<Sample xmlns=\"" + Uri + "\"><Node><Identifier " + types + ">ns=1;s=node</Identifier></Node>" +
                    "<Inner><TypeId " + types + "><Identifier>ns=2;i=33</Identifier></TypeId>" +
                    "<Body " + types + "><LaterSample xmlns=\"" + InnerUri + "\"/></Body></Inner></Sample>"));
        }

        /// <summary>
        /// A structure in another namespace than <see cref="Sample"/>.
        /// </summary>
        public sealed class LaterSample : IEncodeable
        {
            public ExpandedNodeId TypeId => new(31u, InnerUri);

            public ExpandedNodeId BinaryEncodingId => new(32u, InnerUri);

            public ExpandedNodeId XmlEncodingId => new(33u, InnerUri);

            public void Encode(IEncoder encoder)
            {
            }

            public void Decode(IDecoder decoder)
            {
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is LaterSample;
            }

            public object Clone()
            {
                return new LaterSample();
            }
        }

        /// <summary>
        /// A message with fields that can only have one type. The sender writes any body to them.
        /// </summary>
        public sealed class TypedSample : IEncodeable
        {
            public ExtensionObject Raw { get; set; }

            public InnerSample? Inner { get; set; }

            public ArrayOf<InnerSample> Items { get; set; }

            public ExpandedNodeId TypeId => new(41u, Uri);

            public ExpandedNodeId BinaryEncodingId => new(42u, Uri);

            public ExpandedNodeId XmlEncodingId => new(43u, Uri);

            public void Encode(IEncoder encoder)
            {
                encoder.PushNamespace(Uri);
                encoder.WriteExtensionObject("Inner", Raw);
                encoder.WriteExtensionObjectArray("Items", [Raw]);
                encoder.PopNamespace();
            }

            public void Decode(IDecoder decoder)
            {
                decoder.PushNamespace(Uri);
                Inner = decoder.ReadEncodeableAsExtensionObject<InnerSample>("Inner");
                Items = decoder.ReadEncodeableArrayAsExtensionObjects<InnerSample>("Items");
                decoder.PopNamespace();
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is TypedSample other && other.Raw == Raw;
            }

            public object Clone()
            {
                return new TypedSample { Raw = Raw, Inner = Inner, Items = Items };
            }
        }

        /// <summary>
        /// The fields of a <see cref="OtherTypedSample"/>.
        /// </summary>
        public enum TypedField
        {
            Single,
            Array
        }

        /// <summary>
        /// A message with one field that can only have one type, which is not that of the body.
        /// </summary>
        public sealed class OtherTypedSample : IEncodeable
        {
            public ExtensionObject Raw { get; set; }

            public TypedField Field { get; set; }

            public ExpandedNodeId TypeId => new(51u, Uri);

            public ExpandedNodeId BinaryEncodingId => new(52u, Uri);

            public ExpandedNodeId XmlEncodingId => new(53u, Uri);

            public void Encode(IEncoder encoder)
            {
                encoder.PushNamespace(Uri);
                bool isArray = Field == TypedField.Array;
                encoder.WriteExtensionObject("Inner", isArray ? default : Raw);
                encoder.WriteExtensionObjectArray("Items", isArray ? [Raw] : []);
                encoder.PopNamespace();
            }

            public void Decode(IDecoder decoder)
            {
                decoder.PushNamespace(Uri);
                decoder.ReadEncodeableAsExtensionObject<LaterSample>("Inner");
                decoder.ReadEncodeableArrayAsExtensionObjects<LaterSample>("Items");
                decoder.PopNamespace();
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is OtherTypedSample other && other.Raw == Raw && other.Field == Field;
            }

            public object Clone()
            {
                return new OtherTypedSample { Raw = Raw, Field = Field };
            }
        }

        /// <summary>
        /// The tables a retained body is written with, compared with those it was received with.
        /// </summary>
        public enum RetainedTables
        {
            Same,
            FewerNamespaces,
            FewerServers,
            Mapped,
            MappedToTheSame
        }

        /// <summary>
        /// Retains every body and lets it be written wherever the encoder can write it.
        /// </summary>
        private sealed class RetainingPolicy : IExtensionObjectCapturePolicy
        {
            /// <summary>
            /// The number of namespaces known when the body was received.
            /// </summary>
            public int Namespaces { get; init; } = 4;

            /// <summary>
            /// The number of servers known when the body was received.
            /// </summary>
            public int Servers { get; init; } = 1;

            public bool HasTableSizes(int namespaceCount, int serverCount)
            {
                return Math.Max(namespaceCount, 1) == Namespaces && Math.Max(serverCount, 1) == Servers;
            }

            public bool TrySelect(
                IServiceMessageContext context,
                ExpandedNodeId typeId,
                string? fieldName,
                bool inVariant,
                [NotNullWhen(true)] out IExtensionObjectCapturePolicy? selected)
            {
                selected = this;
                return true;
            }

            public void ValidateForwarding(
                ExpandedNodeId typeId,
                ExtensionObjectEncoding bodyEncoding,
                IEncoder encoder)
            {
            }
        }

        /// <summary>
        /// A message with several values, which are written in their order.
        /// </summary>
        public sealed class Triple : IEncodeable
        {
            public ExtensionObject First { get; set; }

            public ExtensionObject Second { get; set; }

            public ExpandedNodeId Third { get; set; }

            public ExpandedNodeId TypeId => new(21u, Uri);

            public ExpandedNodeId BinaryEncodingId => new(22u, Uri);

            public ExpandedNodeId XmlEncodingId => new(23u, Uri);

            public void Encode(IEncoder encoder)
            {
                encoder.WriteExtensionObject("First", First);
                encoder.WriteExtensionObject("Second", Second);
                encoder.WriteExpandedNodeId("Third", Third);
            }

            public void Decode(IDecoder decoder)
            {
                First = decoder.ReadExtensionObject("First");
                Second = decoder.ReadExtensionObject("Second");
                Third = decoder.ReadExpandedNodeId("Third");
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is Triple other &&
                    other.First == First &&
                    other.Second == Second &&
                    other.Third == Third;
            }

            public object Clone()
            {
                return new Triple { First = First, Second = Second, Third = Third };
            }
        }
    }
}
