// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.ComplexTypes;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests.ComplexTypes
{
    /// <summary>
    /// Counts service requests from the real loader, node cache and session browser.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    public sealed class ComplexTypeDiscoveryTests
    {
        /// <summary>
        /// A level wider than the LRU must not be fetched again to discover its children or encodings.
        /// </summary>
        [TestCase(390, 4096, 0u, false)]
        [TestCase(21, 6, 4u, false)]
        [TestCase(21, 6, 4u, true)]
        public async Task LoadBatchesEachLevelOnceAsync(int count, int capacity, uint limit, bool omitNames)
        {
            using var session = SessionMock.Create();
            session.OperationLimits.MaxNodesPerBrowse = limit;
            ushort ns = session.NamespaceUris.GetIndexOrAppend("urn:test:discovery");
            NodeId[] types = [.. Enumerable.Range(1, count).Select(i => new NodeId((uint)i, ns))];
            var browsed = new List<NodeId>();
            var batches = new List<int>();
            int reads = 0;

            BrowseResult Browse(BrowseDescription item)
            {
                NodeId id = item.NodeId;
                browsed.Add(id);
                if (id == DataTypeIds.Enumeration)
                {
                    return new BrowseResult { References = [] };
                }
                if (id == DataTypeIds.Structure)
                {
                    return new BrowseResult
                    {
                        References = [.. types.Select(type => new ReferenceDescription
                        {
                            NodeId = type,
                            ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                            IsForward = true
                        })]
                    };
                }
                if (id.TryGetValue(out string _))
                {
                    return new BrowseResult { References = [] };
                }
                if (limit != 0 && id == types[0])
                {
                    return new BrowseResult { References = [], ContinuationPoint = ByteString.From("more"u8) };
                }
                return EncodingPage(id, omitNames);
            }

            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .Returns((BrowseRequest request, CancellationToken _) =>
                {
                    batches.Add(request.NodesToBrowse.Count);
                    return new ValueTask<IServiceResponse>(new BrowseResponse
                    {
                        Results = request.NodesToBrowse.ConvertAll(Browse)
                    });
                });
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseNextRequest>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseNextResponse
                {
                    Results = [EncodingPage(types[0], omitNames)]
                })).Verifiable(limit == 0 ? Times.Never() : Times.Once());
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<ReadRequest>(), It.IsAny<CancellationToken>()))
                .Returns((ReadRequest request, CancellationToken _) =>
                {
                    reads++;
                    return new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = request.NodesToRead.ConvertAll(ReadAttribute)
                    });
                });

            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var resolver = new NodeCacheResolver(session, TimeSpan.FromMinutes(5), capacity, telemetry);
            using var system = new ComplexTypeSystem(resolver, telemetry);
            Assert.That(await system.LoadAsync(throwOnError: true).ConfigureAwait(false), Is.True);
            Assert.That(system.GetDefinedTypes(), Has.Count.EqualTo(count));
            IEnumerable<NodeId> expected = types.Append(DataTypeIds.Structure).Append(DataTypeIds.Enumeration);
            if (omitNames)
            {
                expected = expected.Concat(types.Select(EncodingId));
            }
            Assert.That(browsed, Is.EquivalentTo(expected));
            int typeBatches = limit == 0 ? 1 : 1 + ((count - 1) / (int)limit);
            Assert.That(batches, Has.Count.EqualTo(2 + (typeBatches * (omitNames ? 2 : 1))));
            Assert.That(batches.Max(), Is.EqualTo(limit == 0 ? count : (int)limit));
            Assert.That(reads, Is.EqualTo(omitNames ? 4 : 2));
            session.Channel.Verify();
            foreach (NodeId type in types)
            {
                var encodingId = NodeId.ToExpandedNodeId(EncodingId(type), session.NamespaceUris);
                Assert.That(session.Factory.TryGetEncodeableType(encodingId, out _), Is.True, type.ToString());
            }
        }

        private static NodeId EncodingId(NodeId type)
        {
            return new NodeId("Binary" + type.IdentifierAsString, type.NamespaceIndex);
        }

        private static BrowseResult EncodingPage(NodeId type, bool omitNames)
        {
            return new BrowseResult
            {
                References =
                [
                    new ReferenceDescription
                    {
                        ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                        IsForward = true,
                        NodeId = EncodingId(type),
                        BrowseName = omitNames ? default : new QualifiedName(BrowseNames.DefaultBinary)
                    }
                ]
            };
        }

        private static DataValue ReadAttribute(ReadValueId item)
        {
            NodeId id = item.NodeId;
            bool encoding = id.TryGetValue(out string _);
            string name = encoding ? BrowseNames.DefaultBinary : "Type" + id.IdentifierAsString;
            return item.AttributeId switch
            {
                Attributes.NodeClass => new DataValue((int)(encoding ? NodeClass.Object : NodeClass.DataType)),
                Attributes.EventNotifier => new DataValue((byte)0),
                Attributes.NodeId => new DataValue(id),
                Attributes.BrowseName => new DataValue(new QualifiedName(name, id.NamespaceIndex)),
                Attributes.DisplayName => new DataValue(new LocalizedText(name)),
                Attributes.IsAbstract => new DataValue(false),
                Attributes.DataTypeDefinition => new DataValue(new ExtensionObject(new StructureDefinition
                {
                    BaseDataType = DataTypeIds.Structure,
                    DefaultEncodingId = EncodingId(id),
                    Fields = [new StructureField { Name = "X", DataType = DataTypeIds.Int32, ValueRank = -1 }]
                })),
                _ => DataValue.FromStatusCode(StatusCodes.BadAttributeIdInvalid)
            };
        }
    }
}
