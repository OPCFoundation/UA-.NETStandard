// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.ComplexTypes;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests.ComplexTypes
{
    [TestFixture]
    [Category("Client")]
    public sealed class NodeCacheResolverReviewTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task BrowseForEncodingsSkipsUnresolvedTargetsAsync(bool returnNull)
        {
            using var session = SessionMock.Create();
            ushort ns = session.NamespaceUris.GetIndexOrAppend("urn:test:missing-encoding");
            ushort otherNs = session.NamespaceUris.GetIndexOrAppend("urn:test:valid-encoding");
            var typeId = new NodeId(1u, ns);
            var otherTypeId = new NodeId(1u, otherNs);
            var binaryId = new NodeId(2u, ns);
            var otherBinaryId = new NodeId(2u, otherNs);
            var binary = new Node
            {
                NodeId = binaryId,
                BrowseName = new QualifiedName(BrowseNames.DefaultBinary)
            };
            var otherBinary = new Node
            {
                NodeId = otherBinaryId,
                BrowseName = new QualifiedName(BrowseNames.DefaultBinary)
            };
            // A failed target read can leave a nameless placeholder or a null cache entry.
            INode unresolved = returnNull ? null! : new Node { NodeId = new NodeId(3u, ns) };
            var cache = new Mock<INodeCache>(MockBehavior.Strict);
            cache.SetupGet(value => value.NamespaceUris).Returns(session.NamespaceUris);
            cache.Setup(value => value.GetReferencesAsync(
                    typeId, ReferenceTypeIds.HasEncoding, false, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync([unresolved, binary]);
            cache.Setup(value => value.GetReferencesAsync(
                    It.Is<ArrayOf<NodeId>>(ids => ids.Count == 2 && ids[0] == typeId && ids[1] == otherTypeId),
                    It.Is<ArrayOf<NodeId>>(ids => ids.Count == 1 && ids[0] == ReferenceTypeIds.HasEncoding),
                    false, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync([unresolved, binary, otherBinary]);
            cache.Setup(value => value.GetReferencesAsync(
                    It.Is<ArrayOf<NodeId>>(ids =>
                        ids.Count == 2 && ids[0] == binaryId && ids[1] == otherBinaryId),
                    It.Is<ArrayOf<NodeId>>(ids =>
                        ids.Count == 1 && ids[0] == ReferenceTypeIds.HasDescription),
                    false, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync([])
                .Verifiable(Times.Once);
            using var resolver = new NodeCacheResolver(session, cache.Object, NUnitTelemetryContext.Create());
            string[] supportedEncodings = [BrowseNames.DefaultBinary, BrowseNames.DefaultXml];

            ArrayOf<NodeId> batch = await resolver.BrowseForEncodingsAsync(
                [typeId, otherTypeId], supportedEncodings).ConfigureAwait(false);
            (ArrayOf<NodeId> encodings, ExpandedNodeId binaryEncodingId, ExpandedNodeId xmlEncodingId) =
                await resolver.BrowseForEncodingsAsync(typeId, supportedEncodings).ConfigureAwait(false);

            Assert.That(batch.ToList(), Is.EqualTo(new[] { binaryId, otherBinaryId }));
            Assert.That(encodings.ToList(), Is.EqualTo(new[] { binaryId }));
            Assert.That(binaryEncodingId,
                Is.EqualTo(NodeId.ToExpandedNodeId(binaryId, session.NamespaceUris)));
            Assert.That(xmlEncodingId.IsNull, Is.True);
            cache.Verify();
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DictionaryNamespaceLookupIsolatesNodeErrorsButNotCancellationAsync(bool cancel)
        {
            using var session = SessionMock.Create();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ushort ns = session.NamespaceUris.GetIndexOrAppend("urn:test:good-dictionary");
            var stale = new NodeId(1u, ns);
            var good = new NodeId(2u, ns);
            var namespaceProperty = new NodeId(3u, ns);
            var description = new NodeId(4u, ns);
            var cache = new Mock<INodeCache>();
            cache.SetupGet(value => value.NamespaceUris).Returns(session.NamespaceUris);
            cache.Setup(value => value.GetReferencesAsync(
                    It.IsAny<NodeId>(), It.IsAny<NodeId>(), It.IsAny<bool>(),
                    false, It.IsAny<CancellationToken>()))
                .Returns((NodeId id, NodeId reference, bool inverse, bool _, CancellationToken ct) =>
                {
                    ArrayOf<INode> result = [];
                    if (id == ObjectIds.OPCBinarySchema_TypeSystem)
                    {
                        result = [new Node { NodeId = stale }, new Node { NodeId = good }];
                    }
                    else if (reference == ReferenceTypeIds.HasProperty)
                    {
                        if (id == stale)
                        {
                            if (cancel)
                            {
                                timeout.Cancel();
                                throw new OperationCanceledException(ct);
                            }
                            throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
                        }
                        result =
                        [
                            new Node { NodeId = namespaceProperty, BrowseName = new QualifiedName(BrowseNames.NamespaceUri) }
                        ];
                    }
                    else if (inverse)
                    {
                        result = [new Node { NodeId = ObjectIds.OPCBinarySchema_TypeSystem }];
                    }
                    else if (id == good)
                    {
                        result = [new Node { NodeId = description }];
                    }
                    return new ValueTask<ArrayOf<INode>>(result);
                });
            cache.Setup(value => value.GetReferencesAsync(
                    It.IsAny<ArrayOf<NodeId>>(), It.IsAny<ArrayOf<NodeId>>(),
                    false, false, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ArrayOf<INode>>([]));
            cache.Setup(value => value.GetValuesAsync(
                    It.IsAny<ArrayOf<NodeId>>(), It.IsAny<CancellationToken>()))
                .Returns((ArrayOf<NodeId> ids, CancellationToken _) =>
                    new ValueTask<ArrayOf<DataValue>>(ids.ConvertAll(id =>
                        new DataValue(id == namespaceProperty ? "urn:test:good-dictionary" : "GoodType"))));
            var schema = ByteString.From("""
                <opc:TypeDictionary xmlns:opc="http://opcfoundation.org/BinarySchema/"
                    TargetNamespace="urn:test:good-dictionary" DefaultByteOrder="LittleEndian">
                    <opc:StructuredType Name="GoodType">
                        <opc:Field Name="Value" TypeName="opc:Int32" />
                    </opc:StructuredType>
                </opc:TypeDictionary>
                """u8);
            session.Channel.Setup(channel => channel.SendRequestAsync(
                    It.IsAny<ReadRequest>(), It.IsAny<CancellationToken>()))
                .Returns((ReadRequest request, CancellationToken _) =>
                    new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = request.NodesToRead.ConvertAll(item => item.NodeId == good
                            ? new DataValue(schema)
                            : DataValue.FromStatusCode(StatusCodes.BadNodeIdUnknown))
                    }));
            using var resolver = new NodeCacheResolver(session, cache.Object, NUnitTelemetryContext.Create());

            if (cancel)
            {
                await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                    await resolver.LoadDataTypeSystem(ct: timeout.Token).ConfigureAwait(false));
                return;
            }

            IReadOnlyDictionary<NodeId, DataDictionary> dictionaries = await resolver
                .LoadDataTypeSystem(ct: timeout.Token).ConfigureAwait(false);

            Assert.That(dictionaries.Keys, Is.EquivalentTo([good]));
            Assert.That(dictionaries[good].TypeDictionary!.TargetNamespace, Is.EqualTo("urn:test:good-dictionary"));
            Assert.That(dictionaries[good].DataTypes[description].Name, Is.EqualTo("GoodType"));
            Assert.That(dictionaries[good].GetSchema(description), Does.Contain("GoodType"));
            session.Channel.Verify(channel => channel.SendRequestAsync(
                It.Is<ReadRequest>(request => request.NodesToRead.Contains(item => item.NodeId == stale)),
                It.IsAny<CancellationToken>()), Times.Never);
        }
    }
}
