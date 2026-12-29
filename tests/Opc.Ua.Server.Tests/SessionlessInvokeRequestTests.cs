// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Text;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Decoding of the SessionlessInvoke envelope (OPC 10000-4 §6.3.2) from input that is
    /// not trusted: index mapping, limits and malformed messages.
    /// </summary>
    [TestFixture]
    [Category("Session")]
    [Parallelizable]
    public class SessionlessInvokeRequestTests
    {
        private const string First = "urn:server:first";
        private const string Second = "urn:server:second";

        [Test]
        public void IndexesAreMappedByUri([Values] bool json)
        {
            SessionlessInvokeRequest envelope = Create(
                new AddReferencesRequest
                {
                    ReferencesToAdd =
                    [
                        new AddReferencesItem
                        {
                            SourceNodeId = new NodeId("a", 1),
                            ReferenceTypeId = new NodeId(35, 0),
                            TargetNodeId = new ExpandedNodeId("b", 2, null, 1)
                        }
                    ]
                });
            envelope.NamespaceUris = [Second, First];
            envelope.ServerUris = [Second];

            var request = (AddReferencesRequest)Decode(envelope, json).Request!;

            AddReferencesItem item = request.ReferencesToAdd[0];
            Assert.That(item.SourceNodeId, Is.EqualTo(new NodeId("a", 2)));
            Assert.That(item.ReferenceTypeId, Is.EqualTo(new NodeId(35, 0)));
            Assert.That(item.TargetNodeId.NamespaceIndex, Is.EqualTo(1));
            Assert.That(item.TargetNodeId.ServerIndex, Is.EqualTo(2));
        }

        [Test]
        public void IndexesInNestedValuesAreMapped([Values] bool json)
        {
            SessionlessInvokeRequest envelope = Create(
                new WriteRequest
                {
                    NodesToWrite =
                    [
                        new WriteValue
                        {
                            NodeId = new NodeId("a", 1),
                            AttributeId = Attributes.Value,
                            Value = new DataValue(new Variant(new ExtensionObject(new ReadValueId
                            {
                                NodeId = new NodeId("nested", 1),
                                DataEncoding = new QualifiedName("name", 1)
                            })))
                        }
                    ]
                });
            envelope.NamespaceUris = [Second];

            var request = (WriteRequest)Decode(envelope, json).Request!;

            Assert.That(
                request.NodesToWrite[0].Value.WrappedValue.TryGetValue(out ExtensionObject value), Is.True);
            Assert.That(value.TryGetValue(out ReadValueId nested), Is.True);
            Assert.That(nested.NodeId, Is.EqualTo(new NodeId("nested", 2)));
            Assert.That(nested.DataEncoding, Is.EqualTo(new QualifiedName("name", 2)));
        }

        /// <summary>
        /// A structure may arrive with a binary or an XML body in every message (OPC 10000-6
        /// §5.2.2.15, §5.4.2.16). The server knows its type, so its indexes are mapped as well.
        /// </summary>
        [Test]
        public void IndexesInEncodedBodiesAreMapped([Values] bool json, [Values] bool xml)
        {
            using var encoder = new BinaryEncoder(Context());
            new ReadValueId
            {
                NodeId = new NodeId("nested", 1),
                DataEncoding = new QualifiedName("name", 1)
            }.Encode(encoder);
            SessionlessInvokeRequest envelope = CreateWrite(xml
                ? new ExtensionObject(
                    ObjectIds.ReadValueId_Encoding_DefaultXml,
                    XmlElement.From(
                        "<ReadValueId xmlns=\"" +
                        Ua.Namespaces.OpcUaXsd +
                        "\">" +
                        "<NodeId><Identifier>ns=1;s=nested</Identifier></NodeId>" +
                        "<DataEncoding><NamespaceIndex>1</NamespaceIndex><Name>name</Name></DataEncoding>" +
                        "</ReadValueId>"))
                : new ExtensionObject(
                    ObjectIds.ReadValueId_Encoding_DefaultBinary,
                    encoder.CloseAndReturnBuffer()!.ToByteString()));
            envelope.NamespaceUris = [Second];

            ExtensionObject value = WrittenValue(Decode(envelope, json));

            Assert.That(value.TryGetValue(out ReadValueId decoded, Context()), Is.True);
            Assert.That(decoded.NodeId, Is.EqualTo(new NodeId("nested", 2)));
            Assert.That(decoded.DataEncoding, Is.EqualTo(new QualifiedName("name", 2)));
        }

        /// <summary>
        /// The indexes in a body of a type the server does not know cannot be mapped. It would
        /// be stored with the indexes of the client, which are those of other namespaces.
        /// </summary>
        [TestCase(false, ExtensionObjectEncoding.Binary, false)]
        [TestCase(false, ExtensionObjectEncoding.Xml, false)]
        [TestCase(true, ExtensionObjectEncoding.Binary, false)]
        [TestCase(true, ExtensionObjectEncoding.Xml, false)]
        [TestCase(true, ExtensionObjectEncoding.Json, false)]
        [TestCase(false, ExtensionObjectEncoding.Binary, true)]
        [TestCase(false, ExtensionObjectEncoding.Xml, true)]
        [TestCase(true, ExtensionObjectEncoding.Binary, true)]
        [TestCase(true, ExtensionObjectEncoding.Xml, true)]
        [TestCase(true, ExtensionObjectEncoding.Json, true)]
        public void BodiesThatCannotBeMappedAreRefused(bool json, ExtensionObjectEncoding encoding, bool nested)
        {
            ExtensionObject body = UnknownBody(encoding);
            if (nested)
            {
                body = new ExtensionObject(new WriteValue { Value = new DataValue(new Variant(body)) });
            }

            SessionlessInvokeRequest envelope = CreateWrite(body);
            envelope.NamespaceUris = [Second];
            AssertRefused(() => Decode(envelope, json), StatusCodes.BadDataTypeIdUnknown, "other index");

            // the server does not know the URI
            envelope.NamespaceUris = [First, "urn:unknown"];
            AssertRefused(() => Decode(envelope, json), StatusCodes.BadDataTypeIdUnknown, "unknown URI");

            envelope.NamespaceUris = [First, Second];
            envelope.ServerUris = [Second, First];
            AssertRefused(() => Decode(envelope, json), StatusCodes.BadDataTypeIdUnknown, "other server");

            // the body can have an index the lists do not define, but the server does
            envelope.NamespaceUris = [First];
            envelope.ServerUris = [First, Second];
            AssertRefused(() => Decode(envelope, json), StatusCodes.BadDataTypeIdUnknown, "undefined index");

            envelope.NamespaceUris = [First, Second];
            envelope.ServerUris = [First];
            AssertRefused(() => Decode(envelope, json), StatusCodes.BadDataTypeIdUnknown, "undefined server");
        }

        /// <summary>
        /// A body of a type the server does not know is kept as it is if its indexes are those
        /// of the server, which is so with the version of the server and with the same tables.
        /// </summary>
        [TestCase(false, ExtensionObjectEncoding.Binary, 0u)]
        [TestCase(false, ExtensionObjectEncoding.Xml, 0u)]
        [TestCase(true, ExtensionObjectEncoding.Binary, 0u)]
        [TestCase(true, ExtensionObjectEncoding.Xml, 0u)]
        [TestCase(true, ExtensionObjectEncoding.Json, 0u)]
        [TestCase(false, ExtensionObjectEncoding.Binary, 5u)]
        [TestCase(false, ExtensionObjectEncoding.Xml, 5u)]
        [TestCase(true, ExtensionObjectEncoding.Binary, 5u)]
        [TestCase(true, ExtensionObjectEncoding.Xml, 5u)]
        [TestCase(true, ExtensionObjectEncoding.Json, 5u)]
        public void BodiesWithTheIndexesOfTheServerAreKept(
            bool json,
            ExtensionObjectEncoding encoding,
            uint urisVersion)
        {
            ExtensionObject body = UnknownBody(encoding);
            SessionlessInvokeRequest envelope = CreateWrite(body);
            envelope.UrisVersion = urisVersion;
            // the lists are ignored if the version is given
            envelope.NamespaceUris = urisVersion == 0 ? [First, Second] : [Second, First];
            envelope.ServerUris = urisVersion == 0 ? [First, Second] : [];

            ExtensionObject value = WrittenValue(Decode(envelope, json));

            Assert.That(value.TypeId, Is.EqualTo(body.TypeId));
            Assert.That(value.Encoding, Is.EqualTo(encoding));
        }

        /// <summary>
        /// A binary body in an XML body belongs to the same message.
        /// </summary>
        [Test]
        public void IndexesInABinaryBodyInAnXmlBodyAreMapped([Values] bool json, [Values] bool knownType)
        {
            using var encoder = new BinaryEncoder(Context());
            new ReadValueId { NodeId = new NodeId("nested", 1) }.Encode(encoder);
            string body = Convert.ToBase64String(encoder.CloseAndReturnBuffer()!);
            NodeId typeId = knownType ? ObjectIds.ReadValueId_Encoding_DefaultBinary : new NodeId(987654u);
            SessionlessInvokeRequest envelope = CreateWrite(new ExtensionObject(
                ObjectIds.WriteValue_Encoding_DefaultXml,
                XmlElement.From(
                    "<WriteValue xmlns=\"" +
                    Ua.Namespaces.OpcUaXsd +
                    "\"><AttributeId>13</AttributeId>" +
                    "<Value><Value><Value><ExtensionObject>" +
                    "<TypeId><Identifier>" +
                    typeId +
                    "</Identifier></TypeId>" +
                    "<Body><ByteString>" +
                    body +
                    "</ByteString></Body>" +
                    "</ExtensionObject></Value></Value></Value></WriteValue>")));
            envelope.NamespaceUris = [Second];

            if (!knownType)
            {
                AssertRefused(() => Decode(envelope, json), StatusCodes.BadDataTypeIdUnknown);
                return;
            }
            Assert.That(WrittenValue(Decode(envelope, json)).TryGetValue(out WriteValue value), Is.True);
            Assert.That(value.Value.WrappedValue.TryGetValue(out ExtensionObject inner), Is.True);
            Assert.That(inner.TryGetValue(out ReadValueId nested), Is.True);
            Assert.That(nested.NodeId, Is.EqualTo(new NodeId("nested", 2)));
        }

        /// <summary>
        /// A JSON body of a type the server does not know is only refused if it can have an
        /// index. JSON clients use URIs instead (OPC 10000-6 §5.4.2.10).
        /// </summary>
        [TestCase(/*lang=json,strict*/ "{\"Id\":\"nsu=urn:server:second;s=a\",\"Name\":\"x\",\"Count\":1}", true)]
        [TestCase(/*lang=json,strict*/ "{\"Id\":\"i=85\",\"Text\":\"answers=1\"}", true)]
        [TestCase(/*lang=json,strict*/ "{\"Ids\":[\"i=85\",\"ns=1;i=1\"]}", false)]
        [TestCase(/*lang=json,strict*/ "{\"Id\":\"svr=1;i=85\"}", false)]
        [TestCase(/*lang=json,strict*/ "{\"Id\":\"svu=urn:server;ns=1;i=85\"}", false)]
        [TestCase(/*lang=json,strict*/ "{\"Name\":\"1:x\"}", false)]
        [TestCase(/*lang=json,strict*/ "{\"Inner\":{\"UaTypeId\":\"i=1\",\"UaEncoding\":1,\"UaBody\":\"AQID\"}}", false)]
        public void JsonBodiesWithoutIndexesAreKept(string body, bool accepted)
        {
            SessionlessInvokeRequest envelope = CreateWrite(new ExtensionObject(UnknownType, body));
            envelope.NamespaceUris = [Second];

            if (!accepted)
            {
                AssertRefused(() => Decode(envelope, json: true), StatusCodes.BadDataTypeIdUnknown);
                return;
            }
            ExtensionObject value = WrittenValue(Decode(envelope, json: true));
            Assert.That(value.TryGetAsJson(out string? kept), Is.True);
            // the fields of the body follow the UaTypeId in the text that is kept
            Assert.That(kept, Does.EndWith("," + body[1..]));
        }

        /// <summary>
        /// The UaTypeId of a structure is mapped whether or not its type is known. It is no
        /// reason to refuse the body, and does not stay in the text with the index of the client.
        /// </summary>
        [TestCase(/*lang=json,strict*/ "{\"Count\":1}", true)]
        [TestCase(/*lang=json,strict*/ "{\"UaEncoding\":0,\"Count\":1}", true)]
        [TestCase(/*lang=json,strict*/ "{\"UaEncoding\":3,\"UaBody\":{\"Count\":1}}", true)]
        [TestCase(/*lang=json,strict*/ "{\"UaEncoding\":3,\"UaBody\":{\"Id\":\"ns=1;i=5\"}}", false)]
        [TestCase(/*lang=json,strict*/ "{\"Count\":1,\"Id\":\"ns=1;i=5\"}", false)]
        [TestCase(/*lang=json,strict*/ "{\"Inner\":{\"UaTypeId\":\"ns=1;i=5\",\"Count\":1}}", false)]
        [TestCase(/*lang=json,strict*/ "{\"Inner\":{\"UaTypeId\":\"i=5\",\"UaEncoding\":1,\"UaBody\":\"AQID\"}}", false)]
        public void TheTypeIdOfAJsonBodyIsMapped(string body, bool accepted)
        {
            SessionlessInvokeRequest envelope = CreateWrite(
                new ExtensionObject(new ExpandedNodeId(new NodeId(987654u, 1)), body));
            envelope.NamespaceUris = [Second];

            if (!accepted)
            {
                AssertRefused(() => Decode(envelope, json: true), StatusCodes.BadDataTypeIdUnknown);
                return;
            }
            ServiceMessageContext context = Context();
            SessionlessInvokeRequest decoded = Decode(envelope, json: true, context);
            ExtensionObject value = WrittenValue(decoded);
            Assert.That(
                ExpandedNodeId.ToNodeId(value.TypeId, context.NamespaceUris),
                Is.EqualTo(new NodeId(987654u, 2)));
            Assert.That(value.TryGetAsJson(out string? kept), Is.True);
            Assert.That(kept, Is.EqualTo(body));

            // the type has the index of the server where the value is written again
            string encoded = Encoding.UTF8.GetString(Encode(decoded.Request!, json: true, context: context));
            Assert.That(encoded, Does.Contain("\"nsu=" + Second + ";i=987654\""));
            Assert.That(encoded, Does.Not.Contain("ns=1"));

            // a type of a namespace the server does not know is one of no namespace
            envelope.NamespaceUris = ["urn:unknown"];
            Assert.That(
                WrittenValue(Decode(envelope, json: true)).TypeId.NamespaceIndex,
                Is.EqualTo(ushort.MaxValue));
        }

        /// <summary>
        /// A body without content has no indexes.
        /// </summary>
        [Test]
        public void EmptyBodiesAreKept([Values] bool json)
        {
            SessionlessInvokeRequest envelope = CreateWrite(
                new ExtensionObject(UnknownType, ByteString.Empty),
                new ExtensionObject(UnknownType));
            envelope.NamespaceUris = [Second];

            var request = (WriteRequest)Decode(envelope, json).Request!;

            Assert.That(request.NodesToWrite.Count, Is.EqualTo(2));
        }

        /// <summary>
        /// A body that is not the structure its type id names is not kept with the indexes of
        /// the client either.
        /// </summary>
        [Test]
        public void DamagedBodiesAreRefusedIfAnIndexChanges([Values] bool json, [Values] bool xml)
        {
            SessionlessInvokeRequest envelope = CreateWrite(xml
                ? new ExtensionObject(
                    ObjectIds.ReadValueId_Encoding_DefaultXml,
                    XmlElement.From(
                        "<ReadValueId xmlns=\"" +
                        Ua.Namespaces.OpcUaXsd +
                        "\">" +
                        "<NodeId><Identifier>none</Identifier></NodeId></ReadValueId>"))
                : new ExtensionObject(
                    ObjectIds.ReadValueId_Encoding_DefaultBinary,
                    new byte[] { 1, 2, 3 }.ToByteString()));
            envelope.NamespaceUris = [Second];

            Assert.That(() => Decode(envelope, json), Throws.InstanceOf<ServiceResultException>());
        }

        /// <summary>
        /// An index the envelope does not define, or whose URI is null, empty or not known,
        /// is no index of the server: it must not address another namespace, also not one the
        /// server adds later.
        /// </summary>
        [Test]
        public void UndefinedIndexesAddressNoNamespace([Values] bool json)
        {
            string?[][] lists =
            [
                [],
                ["urn:unknown", "urn:unknown"],
                [null, null],
                [string.Empty, string.Empty]
            ];
            foreach (string?[] uris in lists)
            {
                SessionlessInvokeRequest envelope = Create(new ReadRequest
                {
                    NodesToRead =
                    [
                        .. new ushort[] { 0, 1, 2, 3, 7, 40000, ushort.MaxValue }
                            .Select(ii => new ReadValueId
                            {
                                NodeId = new NodeId("a", ii),
                                DataEncoding = new QualifiedName("b", ii)
                            })
                    ]
                });
                envelope.NamespaceUris = uris;

                var request = (ReadRequest)Decode(envelope, json).Request!;

                Assert.That(request.NodesToRead[0].NodeId.NamespaceIndex, Is.Zero);
                for (int ii = 1; ii < request.NodesToRead.Count; ii++)
                {
                    string message = $"index {ii} of [{string.Join(",", uris)}]";
                    Assert.That(
                        request.NodesToRead[ii].NodeId.NamespaceIndex,
                        Is.EqualTo(ushort.MaxValue),
                        message);
                    Assert.That(
                        request.NodesToRead[ii].DataEncoding.NamespaceIndex,
                        Is.EqualTo(ushort.MaxValue),
                        message);
                }
            }
        }

        /// <summary>
        /// The same for a ServerIndex, which can be larger than a table can be, and for the
        /// indexes in an ExtensionObject.
        /// </summary>
        [Test]
        public void UndefinedIndexesInValuesAddressNothing([Values] bool json)
        {
            foreach (uint index in new uint[] { 2, 40000, ushort.MaxValue, 70000 })
            {
                SessionlessInvokeRequest envelope = Create(new WriteRequest
                {
                    NodesToWrite =
                    [
                        new WriteValue
                        {
                            NodeId = new NodeId("a", 1),
                            AttributeId = Attributes.Value,
                            Value = new DataValue(new Variant(new ExtensionObject(new AddReferencesItem
                            {
                                SourceNodeId = new NodeId("b", (ushort)Math.Min(index, 60000)),
                                TargetNodeId = new ExpandedNodeId("c", (ushort)Math.Min(index, 60000), null, index)
                            })))
                        }
                    ]
                });
                envelope.NamespaceUris = [First];
                envelope.ServerUris = [First];

                var request = (WriteRequest)Decode(envelope, json).Request!;

                Assert.That(
                    request.NodesToWrite[0].Value.WrappedValue.TryGetValue(out ExtensionObject value), Is.True);
                Assert.That(value.TryGetValue(out AddReferencesItem? item), Is.True);
                Assert.That(item!.SourceNodeId.NamespaceIndex, Is.EqualTo(ushort.MaxValue), $"index {index}");
                Assert.That(item.TargetNodeId.NamespaceIndex, Is.EqualTo(ushort.MaxValue), $"index {index}");
                Assert.That(item.TargetNodeId.ServerIndex, Is.EqualTo(ushort.MaxValue), $"index {index}");
            }
        }

        /// <summary>
        /// A URI may be listed more than once, and the one of namespace 0 too.
        /// </summary>
        [Test]
        public void DuplicateUrisAreMapped()
        {
            SessionlessInvokeRequest envelope = Create(new ReadRequest
            {
                NodesToRead =
                [
                    new ReadValueId { NodeId = new NodeId("a", 1) },
                    new ReadValueId { NodeId = new NodeId("a", 2) },
                    new ReadValueId { NodeId = new NodeId("a", 3) }
                ]
            });
            envelope.NamespaceUris = [Second, Second, Ua.Namespaces.OpcUa];

            var request = (ReadRequest)Decode(envelope).Request!;

            Assert.That(
                request.NodesToRead.ToArray()!.Select(n => n.NodeId.NamespaceIndex),
                Is.EqualTo(new ushort[] { 2, 2, 0 }));
        }

        [Test]
        public void IndexesAreNotMappedIfTheVersionIsGiven([Values] bool json)
        {
            SessionlessInvokeRequest envelope = Create(new AddReferencesRequest
            {
                ReferencesToAdd =
                [
                    new AddReferencesItem
                    {
                        SourceNodeId = new NodeId("a", 1),
                        TargetNodeId = new ExpandedNodeId("b", 1, null, 1)
                    }
                ]
            });
            envelope.UrisVersion = 1;
            foreach (string?[] uris in new string?[][] { [Second], [] })
            {
                envelope.NamespaceUris = uris;
                envelope.ServerUris = uris;

                AddReferencesItem item =
                    ((AddReferencesRequest)Decode(envelope, json).Request!).ReferencesToAdd[0];
                Assert.That(item.SourceNodeId, Is.EqualTo(new NodeId("a", 1)));
                Assert.That(item.TargetNodeId.NamespaceIndex, Is.EqualTo(1));
                Assert.That(item.TargetNodeId.ServerIndex, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// The mapping of an envelope does not stay in the decoder a thread uses again.
        /// </summary>
        [Test]
        public void TheMappingEndsWithTheMessage()
        {
            var read = new ReadRequest { NodesToRead = [new ReadValueId { NodeId = new NodeId("a", 1) }] };
            SessionlessInvokeRequest envelope = Create(read);
            envelope.NamespaceUris = [Second];
            ServiceMessageContext context = Context();

            for (int ii = 0; ii < 3; ii++)
            {
                var mapped = (SessionlessInvokeRequest)BinaryDecoder.DecodeMessageWithThreadDecoder<IServiceRequest>(
                    new ArraySegment<byte>(Encode(envelope, json: false)), context, SessionlessInvokeRequest.Create);
                var plain = (ReadRequest)BinaryDecoder.DecodeMessageWithThreadDecoder<IServiceRequest>(
                    new ArraySegment<byte>(Encode(read, json: false)), context, SessionlessInvokeRequest.Create);

                Assert.That(
                    ((ReadRequest)mapped.Request!).NodesToRead[0].NodeId, Is.EqualTo(new NodeId("a", 2)));
                Assert.That(plain.NodesToRead[0].NodeId, Is.EqualTo(new NodeId("a", 1)));
            }
        }

        [Test]
        public void TooManyUrisAreRefused([Values] bool json, [Values] bool servers)
        {
            foreach (int count in new[] { SessionlessInvokeRequest.MaxUris, SessionlessInvokeRequest.MaxUris + 1 })
            {
                SessionlessInvokeRequest envelope = Create(new ReadRequest());
                string?[] uris = [.. Enumerable.Repeat(First, count)];
                if (servers)
                {
                    envelope.ServerUris = uris;
                }
                else
                {
                    envelope.NamespaceUris = uris;
                }

                if (count > SessionlessInvokeRequest.MaxUris)
                {
                    AssertRefused(() => _ = Decode(envelope, json), StatusCodes.BadEncodingLimitsExceeded);
                }
                else
                {
                    Assert.That(Decode(envelope, json).Request, Is.Not.Null);
                }

                // the lists shall be ignored if there is a version
                envelope.UrisVersion = 1;
                Assert.That(Decode(envelope, json).Request, Is.Not.Null);
            }
        }

        /// <summary>
        /// The limits of the server apply to the arrays and strings of the envelope.
        /// </summary>
        [Test]
        public void TheLimitsOfTheServerApply([Values] bool json)
        {
            ServiceMessageContext context = Context();
            context.MaxArrayLength = 10;
            SessionlessInvokeRequest envelope = Create(new ReadRequest());
            envelope.LocaleIds = [.. Enumerable.Repeat("en", 11)];
            AssertRefused(() => _ = Decode(envelope, json, context), StatusCodes.BadEncodingLimitsExceeded);

            context = Context();
            context.MaxStringLength = 10;
            envelope.LocaleIds = [new string('x', 11)];
            AssertRefused(() => _ = Decode(envelope, json, context), StatusCodes.BadEncodingLimitsExceeded);

            context = Context();
            context.MaxMessageSize = 20;
            AssertRefused(() => _ = Decode(envelope, json, context), StatusCodes.BadEncodingLimitsExceeded);
        }

        /// <summary>
        /// A decoder that cannot translate the indexes must not leave them as they are.
        /// </summary>
        [Test]
        public void ADecoderWithoutIndexMappingIsRefused()
        {
            var decoder = new Mock<IDecoder>();
            decoder.Setup(d => d.Context).Returns(Context());
            decoder.Setup(d => d.ReadUInt32("ServiceId")).Returns(DataTypes.ReadRequest);

            AssertRefused(
                () => new SessionlessInvokeRequest().Decode(decoder.Object),
                StatusCodes.BadDecodingError);
        }

        [Test]
        public void ClonesAreEqualAndIndependent()
        {
            SessionlessInvokeRequest request = CreateRead();
            var requestClone = (SessionlessInvokeRequest)request.Clone();
            Assert.That(requestClone.Request, Is.Not.SameAs(request.Request));
            Assert.That(requestClone.IsEqual(request), Is.True);
            Assert.That(request.IsEqual(request), Is.True);
            Assert.That(request.IsEqual(null), Is.False);
            requestClone.RequestHeader.RequestHandle++;
            Assert.That(requestClone.IsEqual(request), Is.False);

            var response = new SessionlessInvokeResponse(new ReadResponse(), includeUris: true);
            var responseClone = (SessionlessInvokeResponse)response.Clone();
            Assert.That(responseClone.Response, Is.Not.SameAs(response.Response));
            Assert.That(responseClone.IsEqual(response), Is.True);
            Assert.That(response.IsEqual(null), Is.False);
            responseClone.ResponseHeader.RequestHandle++;
            Assert.That(responseClone.IsEqual(response), Is.False);
        }

        /// <summary>
        /// A response without a numeric type id cannot be sent in the envelope.
        /// </summary>
        [Test]
        public void AResponseWithoutANumericTypeIdIsRefused()
        {
            var response = new Mock<IServiceResponse>();
            response.Setup(r => r.TypeId).Returns(new ExpandedNodeId("response", 1));

            AssertRefused(
                () => Encode(new SessionlessInvokeResponse(response.Object, includeUris: false), json: false),
                StatusCodes.BadEncodingError);
        }

        /// <summary>
        /// The body of a service that needs a session is not decoded, so an envelope cannot
        /// be nested in another one either.
        /// </summary>
        [Test]
        public void OnlyBodiesOfSessionlessServicesAreDecoded([Values] bool json)
        {
            SessionlessInvokeRequest inner = Create(new ReadRequest());
            IServiceRequest[] requests = [new CreateSubscriptionRequest(), new CreateSessionRequest(), inner];
            foreach (IServiceRequest request in requests)
            {
                request.RequestHeader = new RequestHeader { RequestHandle = 4711 };
                SessionlessInvokeRequest decoded = Decode(Create(request), json);

                Assert.That(decoded.Request, Is.Null);
                if (request != inner)
                {
                    Assert.That(decoded.RequestHeader.RequestHandle, Is.EqualTo(4711));
                }
            }
        }

        /// <summary>
        /// The envelope is a message only: inside of an ExtensionObject it stays opaque in
        /// JSON, and is not the structure of the DataType in binary. It never changes the
        /// indexes of the message that contains it.
        /// </summary>
        [Test]
        public void AnEnvelopeInAnExtensionObjectIsNotDecoded([Values] bool json)
        {
            ReadRequest inner = new() { NodesToRead = [new ReadValueId { NodeId = new NodeId("a", 1) }] };
            SessionlessInvokeRequest envelope = Create(inner);
            envelope.NamespaceUris = [Second];
            var request = new WriteRequest
            {
                NodesToWrite =
                [
                    new WriteValue { Value = new DataValue(new Variant(new ExtensionObject(envelope))) },
                    new WriteValue { NodeId = new NodeId("a", 1) }
                ]
            };

            byte[] message = Encode(request, json);
            if (!json)
            {
                Assert.That(
                    () => DecodeMessage(message, json, Context()),
                    Throws.InstanceOf<ServiceResultException>());
                return;
            }
            var decoded = (WriteRequest)DecodeMessage(message, json, Context());

            Assert.That(
                decoded.NodesToWrite[0].Value.WrappedValue.TryGetValue(out ExtensionObject value), Is.True);
            Assert.That(value.TryGetValue(out SessionlessInvokeRequest? _), Is.False);
            Assert.That(decoded.NodesToWrite[1].NodeId, Is.EqualTo(new NodeId("a", 1)));
        }

        /// <summary>
        /// Every truncated message is refused with a ServiceResultException.
        /// </summary>
        [Test]
        public void TruncatedMessagesAreRefused()
        {
            byte[] message = Encode(CreateRead(), json: false);
            for (int length = 0; length < message.Length; length++)
            {
                byte[] truncated = message.AsSpan(0, length).ToArray();
                Assert.That(
                    () => DecodeMessage(truncated, json: false, Context()),
                    Throws.InstanceOf<ServiceResultException>(),
                    $"length {length}");
            }
        }

        /// <summary>
        /// A message with a damaged byte is either decoded or refused with a
        /// ServiceResultException.
        /// </summary>
        [Test]
        public void DamagedMessagesDoNotFailUnexpectedly([Values] bool json)
        {
            byte[] message = Encode(CreateRead(), json);
            byte[] values = [0, 1, 0x7F, 0x80, 0xFF];
            for (int ii = 0; ii < message.Length; ii++)
            {
                foreach (byte value in values)
                {
                    byte[] damaged = (byte[])message.Clone();
                    damaged[ii] = value;
                    try
                    {
                        DecodeMessage(damaged, json, Context());
                    }
                    catch (ServiceResultException)
                    {
                        // refused
                    }
                }
            }
        }

        [TestCase("{}", null)]
        [TestCase(/*lang=json,strict*/ "{\"ServiceId\":629}", null)]
        [TestCase(/*lang=json,strict*/ "{\"ServiceId\":629,\"Body\":null}", null)]
        [TestCase(/*lang=json,strict*/ "{\"ServiceId\":629,\"Body\":5}", "invalid")]
        [TestCase(/*lang=json,strict*/ "{\"ServiceId\":629,\"Body\":[]}", "invalid")]
        [TestCase(/*lang=json,strict*/ "{\"ServiceId\":629,\"Body\":{}}", null)]
        [TestCase(/*lang=json,strict*/ "{\"ServiceId\":-1,\"Body\":{}}", null)]
        [TestCase(/*lang=json,strict*/ "{\"ServiceId\":629,\"NamespaceUris\":5,\"Body\":{}}", null)]
        [TestCase(/*lang=json,strict*/ "{\"ServiceId\":629,\"UrisVersion\":\"x\",\"Body\":{}}", null)]
        public void IncompleteJsonDoesNotFailUnexpectedly(string body, string? _)
        {
            string json = "{\"UaTypeId\":\"i=15901\"" + (body.Length > 2 ? "," + body[1..] : "}");
            try
            {
                var envelope = (SessionlessInvokeRequest)DecodeMessage(
                    Encoding.UTF8.GetBytes(json), json: true, Context());
                Assert.That(envelope.RequestHeader, Is.Not.Null);
            }
            catch (ServiceResultException e)
            {
                Assert.That(
                    e.StatusCode,
                    Is.AnyOf(StatusCodes.BadDecodingError, StatusCodes.BadInvalidArgument));
            }
        }

        /// <summary>
        /// A JSON message without the request of the service is refused rather than read as a
        /// request with default values.
        /// </summary>
        [TestCase("")]
        [TestCase(",\"Body\":null")]
        [TestCase(",\"Body\":5")]
        [TestCase(",\"Body\":[]")]
        [TestCase(",\"UrisVersion\":1")]
        public void JsonWithoutABodyIsRefused(string fields)
        {
            AssertRefused(
                () => _ = DecodeMessage(
                    Encoding.UTF8.GetBytes("{\"UaTypeId\":\"i=15901\",\"ServiceId\":629" + fields + "}"),
                    json: true,
                    Context()),
                StatusCodes.BadInvalidArgument);
        }

        /// <summary>
        /// A body with the fields of another service is refused, and none is refused for the
        /// fields of its own service.
        /// </summary>
        [Test]
        public void TheBodyIsTheRequestOfTheService([Values] bool json)
        {
            IServiceRequest[] requests =
            [
                new BrowseRequest(), new BrowseNextRequest(), new TranslateBrowsePathsToNodeIdsRequest(),
                new ReadRequest(), new HistoryReadRequest(), new WriteRequest(), new HistoryUpdateRequest(),
                new CallRequest(), new AddNodesRequest(), new AddReferencesRequest(), new DeleteNodesRequest(),
                new DeleteReferencesRequest(), new QueryFirstRequest(), new QueryNextRequest()
            ];
            foreach (IServiceRequest request in requests)
            {
                Assert.That(request.TypeId.TryGetValue(out uint serviceId), Is.True);
                Assert.That(SessionlessInvokeRequest.IsSessionlessService(serviceId), Is.True);
                Assert.That(Decode(Create(request), json).Request, Is.InstanceOf(request.GetType()));
                if (!json)
                {
                    continue; // most requests with default values are encoded alike
                }

                // the verbose encoding has the fields with default values, too
                Assert.That(
                    ((SessionlessInvokeRequest)DecodeMessage(
                        Encode(Create(request), json, JsonEncoderOptions.Verbose), json, Context())).Request,
                    Is.InstanceOf(request.GetType()));
                foreach (IServiceRequest other in requests.Where(other => other != request))
                {
                    SessionlessInvokeRequest envelope = Create(other);
                    envelope.ServiceId = serviceId;
                    byte[] message = Encode(envelope, json, JsonEncoderOptions.Verbose);
                    AssertRefused(
                        () => _ = DecodeMessage(message, json, Context()),
                        StatusCodes.BadInvalidArgument,
                        $"{other.GetType().Name} sent as {request.GetType().Name}");
                }
            }
        }

        /// <summary>
        /// JSON messages address the namespace by index or by URI.
        /// </summary>
        [TestCase("ns=1;s=a", 2)]
        [TestCase("nsu=urn:server:second;s=a", 2)]
        [TestCase("nsu=urn:server:first;s=a", 1)]
        [TestCase("s=a", 0)]
        public void JsonNodeIdsAreMapped(string nodeId, int expected)
        {
            string json = "{\"UaTypeId\":\"i=15901\",\"NamespaceUris\":[\"" +
                Second +
                "\"]," +
                "\"ServiceId\":629,\"Body\":{\"NodesToRead\":[{\"NodeId\":\"" +
                nodeId +
                "\",\"AttributeId\":13}]}}";

            var envelope = (SessionlessInvokeRequest)DecodeMessage(
                Encoding.UTF8.GetBytes(json), json: true, Context());

            Assert.That(
                ((ReadRequest)envelope.Request!).NodesToRead[0].NodeId,
                Is.EqualTo(new NodeId("a", (ushort)expected)));
        }

        /// <summary>
        /// The services the envelope carries are those the session manager runs without a
        /// session.
        /// </summary>
        [Test]
        public void TheEnvelopeCarriesTheSessionlessServices()
        {
            RequestType[] requestTypes = [.. Enum.GetValues(typeof(RequestType)).Cast<RequestType>()];
            int allowed = 0;
            foreach (RequestType requestType in requestTypes)
            {
                System.Reflection.FieldInfo? field = typeof(DataTypes).GetField(requestType + "Request");
                if (field == null)
                {
                    Assert.That(SessionManager.IsSessionlessService(requestType), Is.False);
                    continue;
                }
                uint serviceId = (uint)field.GetValue(null)!;
                bool sessionless = SessionManager.IsSessionlessService(requestType);
                Assert.That(
                    SessionlessInvokeRequest.IsSessionlessService(serviceId),
                    Is.EqualTo(sessionless),
                    requestType.ToString());
                allowed += sessionless ? 1 : 0;
            }
            Assert.That(allowed, Is.EqualTo(14));
        }

        private static SessionlessInvokeRequest CreateRead()
        {
            SessionlessInvokeRequest envelope = Create(new ReadRequest
            {
                RequestHeader = new RequestHeader
                {
                    AuthenticationToken = new NodeId("token", 0),
                    RequestHandle = 1
                },
                NodesToRead = [new ReadValueId { NodeId = new NodeId("a", 1), AttributeId = 13 }]
            });
            envelope.NamespaceUris = [First, Second];
            envelope.ServerUris = [First];
            envelope.LocaleIds = ["en"];
            return envelope;
        }

        private static SessionlessInvokeRequest CreateWrite(params ExtensionObject[] values)
        {
            return Create(new WriteRequest
            {
                NodesToWrite =
                [
                    .. values.Select(value => new WriteValue
                    {
                        NodeId = new NodeId("a", 0),
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(value))
                    })
                ]
            });
        }

        private static ExtensionObject WrittenValue(SessionlessInvokeRequest envelope)
        {
            DataValue value = ((WriteRequest)envelope.Request!).NodesToWrite[0].Value;
            Assert.That(value.WrappedValue.TryGetValue(out ExtensionObject body), Is.True);
            return body;
        }

        /// <summary>
        /// Creates a body of a type the server does not know.
        /// </summary>
        private static ExtensionObject UnknownBody(ExtensionObjectEncoding encoding)
        {
            return encoding switch
            {
                ExtensionObjectEncoding.Binary => new ExtensionObject(
                    UnknownType, new byte[] { 1, 2, 3 }.ToByteString()),
                ExtensionObjectEncoding.Xml => new ExtensionObject(
                    UnknownType, XmlElement.From("<Unknown xmlns=\"urn:unknown\"><Id>ns=1;s=a</Id></Unknown>")),
                _ => new ExtensionObject(
                    UnknownType, /*lang=json,strict*/ "{\"Id\":\"ns=1;s=a\"}")
            };
        }

        private static ExpandedNodeId UnknownType { get; } = new(987654u);

        private static SessionlessInvokeRequest Create(IServiceRequest request)
        {
            Assert.That(request.TypeId.TryGetValue(out uint serviceId), Is.True);
            return new SessionlessInvokeRequest { ServiceId = serviceId, Request = request };
        }

        private static ServiceMessageContext Context()
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            context.NamespaceUris = new NamespaceTable([Ua.Namespaces.OpcUa, First, Second]);
            context.ServerUris = new StringTable(["urn:server", First, Second]);
            return context;
        }

        private static byte[] Encode(
            IEncodeable message,
            bool json,
            JsonEncoderOptions? options = null,
            ServiceMessageContext? context = null)
        {
            context ??= ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            if (!json)
            {
                return BinaryEncoder.EncodeMessage(message, context);
            }
            using var stream = new System.IO.MemoryStream();
            using (var encoder = new JsonEncoder(stream, context, options ?? JsonEncoderOptions.Compact))
            {
                encoder.EncodeMessage(message, message.TypeId);
            }
            return stream.ToArray();
        }

        private static IServiceRequest DecodeMessage(byte[] message, bool json, ServiceMessageContext context)
        {
            return json
                ? Bindings.JsonRequestMapper.DecodeRequest(message, context)
                : ServiceRequestDecoder.FromBinary(message, context);
        }

        private static SessionlessInvokeRequest Decode(
            SessionlessInvokeRequest envelope,
            bool json = false,
            ServiceMessageContext? context = null)
        {
            return (SessionlessInvokeRequest)DecodeMessage(Encode(envelope, json), json, context ?? Context());
        }

        private static void AssertRefused(Action decode, StatusCode expected, string message = "")
        {
            ServiceResultException? error = Assert.Throws<ServiceResultException>(decode, message);
            Assert.That(error!.StatusCode, Is.EqualTo(expected), message);
        }
    }
}
