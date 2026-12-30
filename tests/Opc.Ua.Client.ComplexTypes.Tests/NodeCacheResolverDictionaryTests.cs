// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.ComplexTypes.Tests
{
    /// <summary>
    /// Exercises the bounded resolver with legacy dictionaries and no DataTypeDefinition.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    public sealed class NodeCacheResolverDictionaryTests
    {
        /// <summary>
        /// A bad dictionary must not be retried outside the scan or hide its valid sibling.
        /// </summary>
        [TestCase("empty")]
        [TestCase("unreadable")]
        [TestCase("malformed")]
        [TestCase("invalidSchema")]
        [TestCase("descriptionReadFailed")]
        [TestCase("sharedDictionary")]
        public async Task LazyLoadSkipsUnrelatedBadDictionaryAsync(string failure)
        {
            await using var session = SessionMock.Create();
            var model = new LegacyModel(session);
            model.AddOtherDictionary(failure);
            using NodeCacheResolver resolver = model.CreateResolver();
            using var system = new ComplexTypeSystem(resolver, model.Telemetry);

            await system.LoadOnDemandAsync([model.Type], 2, allowDictionaryFallback: true, default)
                .ConfigureAwait(false);

            Assert.That(system.GetDefinedDataTypeIds(), Is.EquivalentTo([model.Type]));
            Assert.That(resolver.DataTypeSystem.Keys, Is.EquivalentTo([model.Dictionary]));
            Assert.That(model.OtherReads, Is.EqualTo(1));
        }

        /// <summary>
        /// Skipping the only dictionary cannot make the requested type available.
        /// </summary>
        [Test]
        public async Task LazyLoadRejectsMissingRequestedTypeAsync()
        {
            await using var session = SessionMock.Create();
            var model = new LegacyModel(session);
            model.Values[model.Dictionary] = () => new DataValue(ByteString.Empty);
            using NodeCacheResolver resolver = model.CreateResolver();
            using var system = new ComplexTypeSystem(resolver, model.Telemetry);

            await Assert.ThrowsAsync<DataTypeNotSupportedException>(() =>
                system.LoadOnDemandAsync([model.Type], 2, allowDictionaryFallback: true, default));
            Assert.That(system.GetDefinedDataTypeIds(), Is.Empty);
        }

        /// <summary>
        /// A malformed tail does not refund earlier declarations, and forward targets remain bounded.
        /// </summary>
        [TestCase("malformedAfterTwoTypes")]
        [TestCase("tooManyComponents")]
        public async Task LazyLoadPreservesDictionaryLimitsAsync(string failure)
        {
            await using var session = SessionMock.Create();
            var model = new LegacyModel(session);
            model.AddOtherDictionary(failure);
            using NodeCacheResolver resolver = model.CreateResolver();

            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                () => resolver.LoadDataTypeSystem());
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        /// <summary>
        /// Cancellation during a chunked retry must not be replaced by the initial size error.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task LazyLoadPropagatesDictionaryCancellationAsync(bool chunked)
        {
            await using var session = SessionMock.Create();
            var model = new LegacyModel(session);
            int reads = 0;
            model.Values[model.Dictionary] = () => chunked && ++reads == 1
                ? DataValue.FromStatusCode(StatusCodes.BadEncodingLimitsExceeded)
                : throw new OperationCanceledException();
            using NodeCacheResolver resolver = model.CreateResolver();

            await Assert.CatchAsync<OperationCanceledException>(() => resolver.LoadDataTypeSystem());
        }

        /// <summary>
        /// A server limit or lost channel is not a failure of one dictionary.
        /// </summary>
        [TestCaseSource(nameof(ServiceFailures))]
        public async Task LazyLoadPropagatesServiceFailuresAsync(StatusCode status, bool chunked)
        {
            await using var session = SessionMock.Create();
            var model = new LegacyModel(session);
            int reads = 0;
            model.Values[model.Dictionary] = () => chunked && ++reads == 1
                ? DataValue.FromStatusCode(StatusCodes.BadEncodingLimitsExceeded)
                : throw new ServiceResultException(status);
            using NodeCacheResolver resolver = model.CreateResolver();

            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                () => resolver.LoadDataTypeSystem());
            Assert.That(error.StatusCode, Is.EqualTo(status));
        }

        /// <summary>
        /// Ambiguous descriptions and encodings must not interrupt discovery in the same dictionary.
        /// </summary>
        [TestCase(false, 2)]
        [TestCase(true, 3)]
        public async Task LazyLoadSkipsOnlyTheAmbiguousTypeAsync(bool sharedEncoding, int count)
        {
            await using var session = SessionMock.Create();
            var model = new LegacyModel(session);
            model.AddSharedDescription(sharedEncoding, count);
            using NodeCacheResolver resolver = model.CreateResolver();
            using var system = new ComplexTypeSystem(resolver, model.Telemetry);

            await system.LoadOnDemandAsync([model.Type], 2, allowDictionaryFallback: true, default)
                .ConfigureAwait(false);

            Assert.That(system.GetDefinedDataTypeIds(), Is.EquivalentTo([model.Type]));
            Assert.That(model.AmbiguousTargetReads, Is.Zero);
        }

        /// <summary>
        /// Once two owners have been seen, the revised continuation point is released, not followed.
        /// </summary>
        [Test]
        public async Task AmbiguousInverseBrowseReleasesSecondPageAsync()
        {
            await using var session = SessionMock.Create();
            ushort ns = session.NamespaceUris.GetIndexOrAppend("urn:test:shared-description");
            var first = ByteString.From("first"u8);
            var second = ByteString.From("second"u8);
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BrowseResponse { Results = [Page(1, first)] });
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseNextRequest>(), It.IsAny<CancellationToken>()))
                .Returns((BrowseNextRequest request, CancellationToken _) =>
                    new ValueTask<IServiceResponse>(new BrowseNextResponse
                    {
                        Results = request.ContinuationPoints[0] == first ? [Page(2, second)] : []
                    }));
            using var resolver = new NodeCacheResolver(session, NUnitTelemetryContext.Create())
            {
                MaxDictionaryTypes = 2
            };

            var (type, encoding, node) = await resolver.BrowseTypeIdsForDictionaryComponentAsync(new NodeId(3, ns))
                .ConfigureAwait(false);

            Assert.That(type.IsNull, Is.True);
            Assert.That(encoding.IsNull, Is.True);
            Assert.That(node, Is.Null);
            session.Channel.Verify(c => c.SendRequestAsync(
                It.Is<BrowseNextRequest>(r => r.ReleaseContinuationPoints && r.ContinuationPoints[0] == second),
                It.IsAny<CancellationToken>()), Times.Once);
            session.Channel.Verify(c => c.SendRequestAsync(
                It.Is<BrowseNextRequest>(r => !r.ReleaseContinuationPoints),
                It.IsAny<CancellationToken>()), Times.Once);
            session.Channel.Verify(c => c.SendRequestAsync(It.IsAny<ReadRequest>(), It.IsAny<CancellationToken>()),
                Times.Never);

            BrowseResult Page(uint id, ByteString point) => new()
            {
                ContinuationPoint = point,
                References = [Edge(ReferenceTypeIds.HasDescription, new NodeId(id, ns), inverse: true)]
            };
        }

        private static IEnumerable<TestCaseData> ServiceFailures()
        {
            yield return new TestCaseData(StatusCodes.BadTooManyOperations, false);
            yield return new TestCaseData(StatusCodes.BadConnectionClosed, false);
            yield return new TestCaseData(StatusCodes.BadConnectionClosed, true);
        }

        private static ReferenceDescription Edge(NodeId reference, NodeId target, bool inverse = false)
        {
            return new ReferenceDescription
            {
                NodeId = target,
                ReferenceTypeId = reference,
                IsForward = !inverse,
                BrowseName = reference == ReferenceTypeIds.HasEncoding ? new QualifiedName(BrowseNames.DefaultBinary)
                    : default
            };
        }

        private sealed class LegacyModel
        {
            public LegacyModel(SessionMock session)
            {
                m_session = session;
                m_ns = session.NamespaceUris.GetIndexOrAppend("urn:test:legacy");
                Dictionary = new NodeId("Dictionary", m_ns);
                var description = new NodeId("Description", m_ns);
                m_type = new NodeId("GoodType", m_ns);
                Type = NodeId.ToExpandedNodeId(m_type, session.NamespaceUris);
                var encoding = new NodeId("Encoding", m_ns);
                m_edges[m_system] = [Edge(ReferenceTypeIds.HasComponent, Dictionary)];
                m_edges[Dictionary] =
                [
                    Edge(ReferenceTypeIds.HasComponent, m_system, inverse: true),
                    Edge(ReferenceTypeIds.HasComponent, description)
                ];
                m_edges[description] = [Edge(ReferenceTypeIds.HasDescription, encoding, inverse: true)];
                m_edges[encoding] = [Edge(ReferenceTypeIds.HasEncoding, m_type, inverse: true)];
                m_edges[m_type] =
                [
                    Edge(ReferenceTypeIds.HasSubtype, DataTypeIds.Structure, inverse: true),
                    Edge(ReferenceTypeIds.HasEncoding, encoding)
                ];
                Values[Dictionary] = () => new DataValue(s_schema);
                Values[description] = () => new DataValue("GoodType");
                session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<ReadRequest>(), It.IsAny<CancellationToken>()))
                    .Returns((ReadRequest request, CancellationToken _) =>
                        new ValueTask<IServiceResponse>(new ReadResponse
                        {
                            Results = request.NodesToRead.ConvertAll(Read)
                        }));
                session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                    .Returns((BrowseRequest request, CancellationToken _) =>
                        new ValueTask<IServiceResponse>(new BrowseResponse
                        {
                            Results = request.NodesToBrowse.ConvertAll(Browse)
                        }));
            }

            public ITelemetryContext Telemetry { get; } = NUnitTelemetryContext.Create();
            public ExpandedNodeId Type { get; }
            public NodeId Dictionary { get; }
            public Dictionary<NodeId, Func<DataValue>> Values { get; } = [];
            public int OtherReads { get; private set; }
            public int AmbiguousTargetReads { get; private set; }

            public NodeCacheResolver CreateResolver()
            {
                return new NodeCacheResolver(m_session, Telemetry) { MaxDictionaryTypes = 2 };
            }

            public void AddOtherDictionary(string failure)
            {
                var other = new NodeId("Other", m_ns);
                var description = new NodeId("OtherDescription", m_ns);
                m_edges[m_system].Insert(0, Edge(ReferenceTypeIds.HasComponent, other));
                m_edges[other] =
                [
                    Edge(ReferenceTypeIds.HasComponent, m_system, inverse: true),
                    Edge(ReferenceTypeIds.HasComponent, description)
                ];
                if (failure == "sharedDictionary")
                {
                    m_edges[other].Add(Edge(ReferenceTypeIds.HasComponent, ObjectIds.XmlSchema_TypeSystem, true));
                }
                if (failure == "tooManyComponents")
                {
                    m_edges[other].Add(Edge(ReferenceTypeIds.HasComponent, new NodeId(1, m_ns)));
                    m_edges[other].Add(Edge(ReferenceTypeIds.HasComponent, new NodeId(2, m_ns)));
                }
                Values[description] = () => failure == "descriptionReadFailed"
                    ? throw new ServiceResultException(StatusCodes.BadNotReadable)
                    : new DataValue("OtherType");
                Values[other] = () =>
                {
                    OtherReads++;
                    return failure switch
                    {
                        "empty" => new DataValue(ByteString.Empty),
                        "unreadable" => DataValue.FromStatusCode(StatusCodes.BadUserAccessDenied),
                        "malformed" => new DataValue(ByteString.From("<bad"u8)),
                        "invalidSchema" => new DataValue(ByteString.From("<notADictionary/>"u8)),
                        "malformedAfterTwoTypes" =>
                            new DataValue(ByteString.From("<dict><OpaqueType/><StructuredType/><bad"u8)),
                        _ => new DataValue(ByteString.From("""
                            <opc:TypeDictionary xmlns:opc="http://opcfoundation.org/BinarySchema/"
                                TargetNamespace="urn:test:other" DefaultByteOrder="LittleEndian" />
                            """u8))
                    };
                };
            }

            public void AddSharedDescription(bool sharedEncoding, int count)
            {
                var description = new NodeId("Shared", m_ns);
                var encoding = new NodeId("SharedEncoding", m_ns);
                m_edges[Dictionary].Insert(1, Edge(ReferenceTypeIds.HasComponent, description));
                Values[description] = () => new DataValue("SharedType");
                m_edges[description] = [Edge(ReferenceTypeIds.HasDescription, encoding, inverse: true)];
                NodeId source = sharedEncoding ? encoding : description;
                NodeId reference = sharedEncoding ? ReferenceTypeIds.HasEncoding : ReferenceTypeIds.HasDescription;
                m_edges[source] = [];
                for (uint i = 1; i <= count; i++)
                {
                    m_edges[source].Add(Edge(reference, new NodeId(i, m_ns), inverse: true));
                }
            }

            private BrowseResult Browse(BrowseDescription item)
            {
                return new BrowseResult
                {
                    References = m_edges.TryGetValue(item.NodeId, out List<ReferenceDescription>? edges)
                        ? edges.ToArrayOf().Filter(edge =>
                            item.BrowseDirection == BrowseDirection.Both ||
                            (item.ReferenceTypeId == edge.ReferenceTypeId && !edge.IsForward))
                        : []
                };
            }

            private DataValue Read(ReadValueId item)
            {
                NodeId id = item.NodeId;
                if (id.NamespaceIndex == m_ns && id.IdType == IdType.Numeric)
                {
                    AmbiguousTargetReads++;
                }
                string name = id.IdentifierAsString;
                return item.AttributeId switch
                {
                    Attributes.NodeClass => new DataValue((int)(id == m_type ? NodeClass.DataType : NodeClass.Object)),
                    Attributes.NodeId => new DataValue(id),
                    Attributes.BrowseName => new DataValue(new QualifiedName(name, id.NamespaceIndex)),
                    Attributes.DisplayName => new DataValue(new LocalizedText(name)),
                    Attributes.IsAbstract => new DataValue(false),
                    Attributes.EventNotifier => new DataValue((byte)0),
                    Attributes.Value => Values[id](),
                    _ => DataValue.FromStatusCode(StatusCodes.BadAttributeIdInvalid)
                };
            }

            private readonly SessionMock m_session;
            private readonly ushort m_ns;
            private readonly NodeId m_system = ObjectIds.OPCBinarySchema_TypeSystem;
            private readonly NodeId m_type;
            private readonly Dictionary<NodeId, List<ReferenceDescription>> m_edges = [];

            private static readonly ByteString s_schema = ByteString.From("""
                <opc:TypeDictionary xmlns:opc="http://opcfoundation.org/BinarySchema/"
                    TargetNamespace="urn:test:legacy" DefaultByteOrder="LittleEndian">
                    <opc:StructuredType Name="SharedType">
                        <opc:Field Name="X" TypeName="opc:Int32" />
                    </opc:StructuredType>
                    <opc:StructuredType Name="GoodType">
                        <opc:Field Name="Value" TypeName="opc:Int32" />
                    </opc:StructuredType>
                </opc:TypeDictionary>
                """u8);
        }
    }
}
