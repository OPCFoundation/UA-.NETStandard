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
        /// A failed traversal is retryable. A completed pass that reports unsupported types is not a failure.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FullLoadOnlyMarksCompletedTraversalsAsync(bool interrupt)
        {
            await using var session = SessionMock.Create();
            session.SetConnected();
            var resolver = new Mock<IComplexTypeResolver>();
            resolver.SetupGet(r => r.FactoryBuilder).Returns(session.Factory.Builder);
            resolver.SetupGet(r => r.NamespaceUris).Returns(session.NamespaceUris);
            int reads = 0;
            resolver.Setup(r => r.LoadDataTypesAsync(It.IsAny<ExpandedNodeId>(), It.IsAny<bool>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(() => ++reads == 1 && interrupt
                    ? Task.FromException<ArrayOf<INode>>(new ServiceResultException(StatusCodes.BadConnectionClosed))
                    : Task.FromResult(ArrayOf<INode>.Empty));
            var factory = new Mock<IComplexTypeSystemFactory>();
            factory.Setup(f => f.Create(session)).Returns(() => new ComplexTypeSystem(
                resolver.Object, session.MessageContext.Telemetry)
            {
                DisableDataTypeDefinition = true,
                DisableDataTypeDictionary = true
            });
            session.ConfigureComplexTypes(new ClientComplexTypeOptions
            {
                Mode = ComplexTypeMode.Full,
                SystemFactory = factory.Object
            });
            for (int attempt = 0; attempt < 3; attempt++)
            {
                await session.InitializeComplexTypesAsync(session, CancellationToken.None).ConfigureAwait(false);
            }
            Assert.That(reads, Is.EqualTo(interrupt ? 3 : 2));
        }

        /// <summary>
        /// An unmapped namespace contributes no references and must not hide a valid sibling.
        /// </summary>
        [Test]
        public async Task BoundedDiscoverySkipsUnmappedSourcesAsync()
        {
            await using var session = SessionMock.Create();
            var unknown = new ExpandedNodeId("type", "urn:test:unmapped");
            var context = new Mock<INodeCacheContext>(MockBehavior.Strict);
            context.SetupGet(c => c.NamespaceUris).Returns(session.NamespaceUris);
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var cache = new NodeCache(context.Object, telemetry);
            using var resolver = new NodeCacheResolver(session, cache, telemetry) { MaxDictionaryTypes = 1 };

            ArrayOf<NodeId> missing = await resolver.BrowseForEncodingsAsync([unknown], [BrowseNames.DefaultBinary])
                .ConfigureAwait(false);
            Assert.That(missing.IsEmpty, Is.True);

            var type = new NodeId(1, session.NamespaceUris.GetIndexOrAppend("urn:test:mapped"));
            NodeId encoding = EncodingId(type);
            context.Setup(c => c.FetchReferencesAsync(null, type, It.IsAny<CancellationToken>()))
                .ReturnsAsync(EncodingPage(type, omitNames: false).References);
            context.Setup(c => c.FetchNodesAsync(null, It.Is<ArrayOf<NodeId>>(ids =>
                    ids.Count == 1 && ids[0] == encoding), false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResultSet<Node>(
                    [new ObjectNode { NodeId = encoding, BrowseName = new QualifiedName(BrowseNames.DefaultBinary) }],
                    [ServiceResult.Good]));
            context.Setup(c => c.FetchReferencesAsync(null, encoding, It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            ArrayOf<NodeId> encodings = await resolver.BrowseForEncodingsAsync(
                [unknown, type], [BrowseNames.DefaultBinary]).ConfigureAwait(false);
            Assert.That(encodings.Count, Is.EqualTo(1));
            Assert.That(encodings[0], Is.EqualTo(encoding));
        }

        /// <summary>
        /// Legacy discovery rejects an oversized set of enumeration subtypes before fetching their attributes.
        /// </summary>
        [Test]
        public async Task LegacyLimitRejectsEnumTargetsBeforeReadingAttributesAsync()
        {
            await using var session = SessionMock.Create();
            ushort ns = session.NamespaceUris.GetIndexOrAppend("urn:test:enum-limit");
            var context = new Mock<INodeCacheContext>(MockBehavior.Strict);
            context.SetupGet(c => c.NamespaceUris).Returns(session.NamespaceUris);
            context.Setup(c => c.FetchReferencesAsync(null, DataTypeIds.Enumeration, It.IsAny<CancellationToken>()))
                .ReturnsAsync([Target(1), Target(2)]);
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var cache = new NodeCache(context.Object, telemetry);
            using var resolver = new NodeCacheResolver(session, cache, telemetry) { MaxDictionaryTypes = 1 };
            await Assert.ThatAsync(() => resolver.LoadDataTypesAsync(DataTypeIds.Enumeration),
                Throws.TypeOf<ServiceResultException>().With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded)).ConfigureAwait(false);
            context.Verify(c => c.FetchNodesAsync(null, It.IsAny<ArrayOf<NodeId>>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()), Times.Never);

            ReferenceDescription Target(uint id) => new()
            {
                NodeId = new NodeId(id, ns),
                ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                IsForward = true,
                NodeClass = NodeClass.DataType
            };
        }

        /// <summary>
        /// A level wider than the LRU must not be fetched again to discover its children or encodings.
        /// </summary>
        [TestCase(390, 4096, 0u, false)]
        [TestCase(21, 6, 4u, false)]
        [TestCase(21, 6, 4u, true)]
        public Task LoadBatchesEachLevelOnceAsync(int count, int capacity, uint limit, bool omitNames)
        {
            return LoadAndAssertDiscoveryAsync(count, capacity, limit, omitNames, false);
        }

        [Test]
        public Task LoadBatchesEncodingDiscoveryWithInjectedCacheAsync()
        {
            return LoadAndAssertDiscoveryAsync(21, 4096, 0, false, true);
        }

        /// <summary>
        /// Duplicate encoding IDs share an inverse browse. A paged owner must remain in its own slot.
        /// </summary>
        [Test]
        public async Task EncodingOwnersPreserveOrderAcrossBatchesAndPagesAsync()
        {
            await using var session = SessionMock.Create();
            session.OperationLimits.MaxNodesPerBrowse = 2;
            ushort ns = session.NamespaceUris.GetIndexOrAppend("urn:test:owners");
            var first = new NodeId(1, ns);
            var second = new NodeId(2, ns);
            var third = new NodeId(3, ns);
            var batches = new List<int>();
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .Returns((BrowseRequest request, CancellationToken _) =>
                {
                    batches.Add(request.NodesToBrowse.Count);
                    var results = new List<BrowseResult>();
                    foreach (BrowseDescription item in request.NodesToBrowse)
                    {
                        Assert.That(item.BrowseDirection, Is.EqualTo(BrowseDirection.Inverse));
                        Assert.That(item.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasEncoding));
                        Assert.That(item.IncludeSubtypes, Is.False);
                        Assert.That(item.NodeClassMask, Is.EqualTo((uint)NodeClass.DataType));
                        results.Add(item.NodeId == EncodingId(first)
                            ? new BrowseResult { ContinuationPoint = ByteString.From("owner"u8), References = [] }
                            : new BrowseResult
                            {
                                References = [Owner(item.NodeId == EncodingId(second) ? second : third)]
                            });
                    }
                    return new ValueTask<IServiceResponse>(new BrowseResponse { Results = results.ToArrayOf() });
                });
            var firstId = NodeId.ToExpandedNodeId(first, session.NamespaceUris);
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseNextRequest>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseNextResponse
                {
                    Results = [new BrowseResult { References = [Owner(first), Owner(firstId)] }]
                })).Verifiable(Times.Once);
            using var resolver = new NodeCacheResolver(session, NUnitTelemetryContext.Create());

            ArrayOf<ExpandedNodeId> owners = await resolver.ResolveEncodingIdsAsync(
                [
                    EncodingId(first), EncodingId(second),
                    NodeId.ToExpandedNodeId(EncodingId(first), session.NamespaceUris), EncodingId(third)
                ], default).ConfigureAwait(false);

            Assert.That(owners.ToList(), Is.EqualTo(new[]
            {
                firstId, NodeId.ToExpandedNodeId(second, session.NamespaceUris),
                firstId, NodeId.ToExpandedNodeId(third, session.NamespaceUris)
            }));
            Assert.That(batches, Is.EqualTo([2, 1]));
            session.Channel.Verify();
        }

        /// <summary>
        /// A valid result for a sibling cannot compensate for a failed or ambiguous source.
        /// </summary>
        [TestCase("missing")]
        [TestCase("ambiguous")]
        [TestCase("wrongClass")]
        [TestCase("remote")]
        [TestCase("denied")]
        public async Task EncodingOwnersRejectInvalidSourceAsync(string failure)
        {
            await using var session = SessionMock.Create();
            ushort ns = session.NamespaceUris.GetIndexOrAppend("urn:test:invalid-owner");
            var first = new NodeId(1, ns);
            var second = new NodeId(2, ns);
            ReferenceDescription wrongClass = Owner(second);
            wrongClass.NodeClass = NodeClass.Object;
            BrowseResult result = failure switch
            {
                "ambiguous" => new BrowseResult { References = [Owner(first), Owner(second)] },
                "wrongClass" => new BrowseResult { References = [wrongClass] },
                "remote" => new BrowseResult
                {
                    References = [Owner(NodeId.ToExpandedNodeId(second, session.NamespaceUris).WithServerIndex(1))]
                },
                "denied" => new BrowseResult { StatusCode = StatusCodes.BadUserAccessDenied },
                _ => new BrowseResult { References = [] }
            };
            StatusCode status = failure switch
            {
                "missing" => StatusCodes.BadNodeIdUnknown,
                "remote" => StatusCodes.BadNodeIdInvalid,
                "denied" => StatusCodes.BadUserAccessDenied,
                _ => StatusCodes.BadTypeMismatch
            };
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse
                {
                    Results = [new BrowseResult { References = [Owner(first)] }, result]
                }));
            using var resolver = new NodeCacheResolver(session, NUnitTelemetryContext.Create());

            await Assert.ThatAsync(
                () => resolver.ResolveEncodingIdsAsync([EncodingId(first), EncodingId(second)], default),
                Throws.InstanceOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(status)).ConfigureAwait(false);
            if (failure == "missing")
            {
                ArrayOf<ExpandedNodeId> owners = await resolver.ResolveEncodingIdsAsync(
                    [EncodingId(first), second], allowDataTypeIds: true, default).ConfigureAwait(false);
                Assert.That(owners[0], Is.EqualTo(NodeId.ToExpandedNodeId(first, session.NamespaceUris)));
                Assert.That(owners[1].IsNull, Is.True);
            }
        }

        /// <summary>
        /// Release the current point if cancellation precedes a late response or interrupts BrowseNext.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AbandonedBrowseReleasesContinuationPointAsync(bool cancelDuringBrowseNext)
        {
            using var session = SessionMock.Create();
            session.OperationLimits.MaxNodesPerBrowse = 1;
            var response = new TaskCompletionSource<IServiceResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var pageStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var page = new TaskCompletionSource<IServiceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var next = new TaskCompletionSource<BrowseNextRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<IServiceResponse>(response.Task))
                .Verifiable(Times.Once);
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseNextRequest>(), It.IsAny<CancellationToken>()))
                .Returns((BrowseNextRequest request, CancellationToken ct) =>
                {
                    if (cancelDuringBrowseNext && !request.ReleaseContinuationPoints)
                    {
                        pageStarted.TrySetResult(true);
                        return new ValueTask<IServiceResponse>(page.Task.WaitAsync(ct));
                    }
                    next.TrySetResult(request);
                    return new ValueTask<IServiceResponse>(new BrowseNextResponse { Results = [new BrowseResult()] });
                });
            using var cache = new NodeCache(new NodeCacheContext(session), NUnitTelemetryContext.Create());
            using var cancellation = new CancellationTokenSource();
            Task<ArrayOf<INode>> lookup = cache.GetReferencesAsync(
                [DataTypeIds.Structure, DataTypeIds.Enumeration], [ReferenceTypeIds.HasSubtype],
                false, false, cancellation.Token).AsTask();

            var point = ByteString.From("more"u8);
            var firstPage = new BrowseResponse
            {
                Results = [new BrowseResult { References = [], ContinuationPoint = point }]
            };
            if (cancelDuringBrowseNext)
            {
                response.SetResult(firstPage);
                await pageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }

            cancellation.Cancel();
            Assert.That(() => lookup, Throws.InstanceOf<OperationCanceledException>());
            if (!cancelDuringBrowseNext)
            {
                response.SetResult(firstPage);
            }

            BrowseNextRequest request = await next.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.That(request.ReleaseContinuationPoints, Is.True);
            Assert.That(request.ContinuationPoints[0], Is.EqualTo(point));
            session.Channel.Verify(c => c.SendRequestAsync(
                It.Is<BrowseNextRequest>(r => r.ReleaseContinuationPoints), CancellationToken.None), Times.Once);
            session.Channel.Verify();
        }

        /// <summary>
        /// An encoding's name can change without invalidating its data type.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task InvalidatedEncodingNameIsReadFromTargetAsync(bool invalidateDuringBrowse)
        {
            using var session = SessionMock.Create();
            ushort ns = session.NamespaceUris.GetIndexOrAppend("urn:test:changed-encoding");
            var type = new NodeId(1, ns);
            NodeId encoding = EncodingId(type);
            var context = new Mock<INodeCacheContext>(MockBehavior.Strict);
            context.SetupGet(c => c.NamespaceUris).Returns(session.NamespaceUris);
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var cache = new NodeCache(context.Object, telemetry);
            using var resolver = new NodeCacheResolver(session, cache, telemetry);
            context.Setup(c => c.FetchReferencesAsync(null, type, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    if (invalidateDuringBrowse)
                    {
                        cache.InvalidateNode(encoding);
                    }
                    return new ValueTask<ArrayOf<ReferenceDescription>>(EncodingPage(type, false).References);
                }).Verifiable(Times.Once);
            context.Setup(c => c.FetchNodesAsync(null, It.Is<ArrayOf<NodeId>>(ids =>
                    ids.Count == 1 && ids[0] == encoding), false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResultSet<Node>(
                    [new ObjectNode { NodeId = encoding, BrowseName = new QualifiedName(BrowseNames.DefaultXml) }],
                    [ServiceResult.Good])).Verifiable(Times.Once);
            context.Setup(c => c.FetchReferencesAsync(null, encoding, It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            using IDisposable scope = cache.BeginDiscovery();
            _ = await cache.GetReferencesAsync(type, ReferenceTypeIds.HasSubtype, false, false, default)
                .ConfigureAwait(false);
            if (!invalidateDuringBrowse)
            {
                cache.InvalidateNode(encoding);
            }
            var result = await resolver.BrowseForEncodingsAsync(
                new ExpandedNodeId(type), [BrowseNames.DefaultBinary, BrowseNames.DefaultXml]).ConfigureAwait(false);

            Assert.That(result.binaryEncodingId.IsNull, Is.True);
            Assert.That(result.xmlEncodingId, Is.EqualTo(NodeId.ToExpandedNodeId(encoding, session.NamespaceUris)));
            context.Verify();
        }

        /// <summary>
        /// Only selected, unregistered structures need target reads when the server omits encoding names.
        /// </summary>
        [Test]
        public async Task MissingNamesArePrefetchedAfterNamespaceAndFactoryFilteringAsync()
        {
            using var session = SessionMock.Create();
            const string ns = "urn:test:selected";
            var selected = new NodeId(1, session.NamespaceUris.GetIndexOrAppend(ns));
            var other = new NodeId(2, session.NamespaceUris.GetIndexOrAppend("urn:test:other"));
            var reads = new List<NodeId>();
            var browses = new List<NodeId>();
            BrowseResult Browse(BrowseDescription item)
            {
                NodeId id = item.NodeId;
                if (id == DataTypeIds.Structure)
                {
                    return new BrowseResult
                    {
                        References = [.. new[] { selected, other }.Select(type => new ReferenceDescription
                        {
                            NodeId = type,
                            ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                            IsForward = true
                        })]
                    };
                }
                if (id == selected || id == other)
                {
                    return EncodingPage(id, true);
                }
                if (id.TryGetValue(out string _))
                {
                    browses.Add(id);
                }
                return new BrowseResult { References = [] };
            }
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .Returns((BrowseRequest request, CancellationToken _) => new ValueTask<IServiceResponse>(
                    new BrowseResponse { Results = request.NodesToBrowse.ConvertAll(Browse) }));
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<ReadRequest>(), It.IsAny<CancellationToken>()))
                .Returns((ReadRequest request, CancellationToken _) =>
                {
                    foreach (ReadValueId item in request.NodesToRead)
                    {
                        if (item.AttributeId == Attributes.BrowseName && item.NodeId.TryGetValue(out string _))
                        {
                            reads.Add(item.NodeId);
                        }
                    }
                    return new ValueTask<IServiceResponse>(
                        new ReadResponse { Results = request.NodesToRead.ConvertAll(ReadAttribute) });
                });

            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var firstResolver = new NodeCacheResolver(session, telemetry);
            using var first = new ComplexTypeSystem(firstResolver, telemetry);
            Assert.That(await first.LoadNamespaceAsync(ns, throwOnError: true).ConfigureAwait(false), Is.True);
            Assert.That(reads, Is.EqualTo(new[] { EncodingId(selected) }));
            Assert.That(browses, Is.EqualTo(reads));

            // A cold cache shares only the session's registered types with the first load.
            reads.Clear();
            browses.Clear();
            using var nextResolver = new NodeCacheResolver(session, telemetry);
            using var next = new ComplexTypeSystem(nextResolver, telemetry);
            Assert.That(await next.LoadAsync(throwOnError: true).ConfigureAwait(false), Is.True);
            Assert.That(reads, Is.EqualTo(new[] { EncodingId(other) }));
            Assert.That(browses, Is.EqualTo(reads));
        }

        private async Task LoadAndAssertDiscoveryAsync(
            int count,
            int capacity,
            uint limit,
            bool omitNames,
            bool injectedCache)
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
            using NodeCache? backingCache = injectedCache
                ? new NodeCache(new NodeCacheContext(session), telemetry, capacity: capacity)
                : null;
            Mock<INodeCache>? decoratedCache = backingCache == null
                ? null
                : CreateCacheDecorator(backingCache);
            using NodeCacheResolver resolver = decoratedCache == null
                ? new NodeCacheResolver(session, TimeSpan.FromMinutes(5), capacity, telemetry)
                : new NodeCacheResolver(session, decoratedCache.Object, telemetry);
            using var system = new ComplexTypeSystem(resolver, telemetry);
            Assert.That(await system.LoadAsync(throwOnError: true).ConfigureAwait(false), Is.True);
            Assert.That(system.GetDefinedTypes(), Has.Count.EqualTo(count));
            IEnumerable<NodeId> expected = types.Append(DataTypeIds.Structure).Append(DataTypeIds.Enumeration);
            if (omitNames || injectedCache)
            {
                expected = expected.Concat(types.Select(EncodingId));
            }
            Assert.That(browsed, Is.EquivalentTo(expected));
            if (injectedCache)
            {
                Assert.That(batches, Has.Count.EqualTo(4));
                Assert.That(batches.Count(size => size == count), Is.EqualTo(2));
                Assert.That(reads, Is.EqualTo(4));
            }
            else
            {
                int typeBatches = limit == 0 ? 1 : 1 + ((count - 1) / (int)limit);
                Assert.That(batches, Has.Count.EqualTo(2 + (typeBatches * (omitNames ? 2 : 1))));
                Assert.That(batches.Max(), Is.EqualTo(limit == 0 ? count : (int)limit));
                Assert.That(reads, Is.EqualTo(omitNames ? 4 : 2));
            }
            session.Channel.Verify();
            foreach (NodeId type in types)
            {
                var encodingId = NodeId.ToExpandedNodeId(EncodingId(type), session.NamespaceUris);
                Assert.That(session.Factory.TryGetEncodeableType(encodingId, out _), Is.True, type.ToString());
            }
        }

        private static Mock<INodeCache> CreateCacheDecorator(NodeCache cache)
        {
            var decorated = new Mock<INodeCache>(MockBehavior.Strict);
            decorated.SetupGet(value => value.NamespaceUris).Returns(cache.NamespaceUris);
            decorated.Setup(value => value.GetNodeAsync(
                    It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns((NodeId nodeId, CancellationToken ct) => cache.GetNodeAsync(nodeId, ct));
            decorated.Setup(value => value.GetNodesAsync(
                    It.IsAny<ArrayOf<NodeId>>(), It.IsAny<CancellationToken>()))
                .Returns((ArrayOf<NodeId> nodeIds, CancellationToken ct) => cache.GetNodesAsync(nodeIds, ct));
            decorated.Setup(value => value.GetValueAsync(
                    It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns((NodeId nodeId, CancellationToken ct) => cache.GetValueAsync(nodeId, ct));
            decorated.Setup(value => value.GetValuesAsync(
                    It.IsAny<ArrayOf<NodeId>>(), It.IsAny<CancellationToken>()))
                .Returns((ArrayOf<NodeId> nodeIds, CancellationToken ct) => cache.GetValuesAsync(nodeIds, ct));
            decorated.Setup(value => value.GetReferencesAsync(
                    It.IsAny<NodeId>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()))
                .Returns((NodeId nodeId, NodeId referenceTypeId, bool isInverse, bool includeSubtypes, CancellationToken ct) =>
                    cache.GetReferencesAsync(
                        nodeId,
                        referenceTypeId,
                        isInverse,
                        includeSubtypes,
                        ct));
            decorated.Setup(value => value.GetReferencesAsync(
                    It.IsAny<ArrayOf<NodeId>>(),
                    It.IsAny<ArrayOf<NodeId>>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()))
                .Returns((ArrayOf<NodeId> nodeIds, ArrayOf<NodeId> referenceTypeIds, bool isInverse,
                    bool includeSubtypes, CancellationToken ct) =>
                    cache.GetReferencesAsync(nodeIds, referenceTypeIds, isInverse, includeSubtypes, ct));
            decorated.Setup(value => value.FindSuperTypeAsync(
                    It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns((NodeId nodeId, CancellationToken ct) => cache.FindSuperTypeAsync(nodeId, ct));
            return decorated;
        }

        private static NodeId EncodingId(NodeId type)
        {
            return new NodeId("Binary" + type.IdentifierAsString, type.NamespaceIndex);
        }

        /// <summary>
        /// Builds an inverse HasEncoding reference from a wire encoding to its owning data type.
        /// </summary>
        private static ReferenceDescription Owner(ExpandedNodeId id)
        {
            return new ReferenceDescription
            {
                ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                IsForward = false,
                NodeClass = NodeClass.DataType,
                NodeId = id
            };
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
