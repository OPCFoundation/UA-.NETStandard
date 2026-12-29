// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.ComplexTypes.Tests.Types
{
    /// <summary>
    /// Unit tests for the pure and mockable surface of the complex type system that
    /// can be exercised through a hand-written resolver without a live session.
    /// </summary>
    [TestFixture]
    [Category("ComplexTypes")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class ComplexTypeSystemUnitTests
    {
        /// <summary>
        /// A root with 389 direct children must not expand those children, even on a cold cache.
        /// </summary>
        [TestCase(1)]
        [TestCase(10)]
        public async Task ExactRootsUseOneBatchAndOnlyTheCandidateFactoryAsync(int count)
        {
            await using var session = SessionMock.Create();
            ushort ns = session.NamespaceUris.GetIndexOrAppend("urn:test:exact");
            var root = new NodeId(1, ns);
            NodeId[] ids = [.. Enumerable.Range(1, count).Select(i => new NodeId((uint)i, ns))];
            var context = new Mock<INodeCacheContext>(MockBehavior.Strict);
            context.SetupGet(c => c.NamespaceUris).Returns(session.NamespaceUris);
            context.Setup(c => c.FetchNodesAsync(null, It.IsAny<ArrayOf<NodeId>>(), false,
                    It.IsAny<CancellationToken>()))
                .Returns((RequestHeader? _, ArrayOf<NodeId> batch, bool _, CancellationToken _) =>
                {
                    Assert.That(batch.ToList(), Is.EquivalentTo(ids));
                    ArrayOf<Node> nodes = batch.ConvertAll<Node>(id => new DataTypeNode
                    {
                        NodeId = id,
                        BrowseName = new QualifiedName("Type" + id.IdentifierAsString, ns),
                        IsAbstract = false,
                        DataTypeDefinition = new ExtensionObject(new StructureDefinition
                        {
                            BaseDataType = DataTypeIds.Structure,
                            Fields = [new StructureField { Name = "X", DataType = DataTypeIds.Int32, ValueRank = -1 }]
                        })
                    });
                    return new ValueTask<ResultSet<Node>>(ResultSet.From(nodes));
                }).Verifiable(Times.Once);
            context.Setup(c => c.FetchReferencesAsync(null, root, It.IsAny<CancellationToken>()))
                .ReturnsAsync(References(root)).Verifiable(count == 1 ? Times.Once() : Times.Never());
            context.Setup(c => c.FetchReferencesAsync(null, It.IsAny<ArrayOf<NodeId>>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader? _, ArrayOf<NodeId> batch, CancellationToken _) =>
                    new ValueTask<ResultSet<ArrayOf<ReferenceDescription>>>(
                        ResultSet.From(batch.ConvertAll(References))))
                .Verifiable(count == 1 ? Times.Never() : Times.Once());

            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var cache = new NodeCache(context.Object, telemetry);
            IEncodeableFactory candidate = EncodeableFactory.Create();
            using var resolver = new NodeCacheResolver(session, cache, telemetry, candidate.Builder);
            using var system = new ComplexTypeSystem(resolver, telemetry);
            ArrayOf<ExpandedNodeId> roots = ids.ToArrayOf(id => NodeId.ToExpandedNodeId(id, session.NamespaceUris));

            await system.LoadExactTypesAsync(roots, default).ConfigureAwait(false);
            await system.LoadExactTypesAsync(roots, default).ConfigureAwait(false);

            Assert.That(system.GetDefinedDataTypeIds(), Is.EquivalentTo(roots.ToList()));
            foreach (ExpandedNodeId id in roots)
            {
                Assert.That(candidate.TryGetEncodeableType(id, out _), Is.True);
                Assert.That(session.Factory.TryGetEncodeableType(id, out _), Is.False);
            }
            context.Verify();

            ArrayOf<ReferenceDescription> References(NodeId id)
            {
                var references = new List<ReferenceDescription>
                {
                    new()
                    {
                        NodeId = DataTypeIds.Structure,
                        ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                        IsForward = false
                    },
                    new()
                    {
                        NodeId = new NodeId("Binary" + id.IdentifierAsString, ns),
                        ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                        IsForward = true,
                        BrowseName = new QualifiedName(BrowseNames.DefaultBinary)
                    }
                };
                if (id == root)
                {
                    references.AddRange(Enumerable.Range(2, 389).Select(i => new ReferenceDescription
                    {
                        NodeId = new NodeId((uint)i, ns),
                        ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                        IsForward = true
                    }));
                }
                return references.ToArrayOf();
            }
        }

        /// <summary>
        /// A load depends on encoding targets even when a cached Browse avoids reading them.
        /// Other loads and unrelated instance changes must not consume its retries.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DiscoveryTracksOnlyItsOwnInputsAndEncodingTargetsAsync(bool warm)
        {
            var type = new NodeId("structure", 2);
            var encoding = new NodeId("binary", 2);
            var other = new NodeId("other", 2);
            var context = new Mock<INodeCacheContext>(MockBehavior.Strict);
            context.SetupGet(c => c.NamespaceUris).Returns(new NamespaceTable());
            context.Setup(c => c.FetchReferencesAsync(null, type, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new ReferenceDescription
                {
                    ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                    IsForward = true,
                    BrowseName = new QualifiedName(BrowseNames.DefaultBinary),
                    NodeId = encoding
                }]);
            context.Setup(c => c.FetchReferencesAsync(null, other, It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            using var cache = new NodeCache(context.Object, NUnitTelemetryContext.Create());
            if (warm)
            {
                _ = await cache.FindSuperTypeAsync(type, default).ConfigureAwait(false);
            }

            using var first = (IComplexTypeLoadScope)cache.BeginDiscovery();
            _ = await cache.FindSuperTypeAsync(type, default).ConfigureAwait(false);
            long initial = first.Generation;
            using var second = (IComplexTypeLoadScope)cache.BeginDiscovery();
            _ = await cache.FindSuperTypeAsync(other, default).ConfigureAwait(false);
            long otherInitial = second.Generation;

            for (uint i = 1; i <= 3; i++)
            {
                cache.InvalidateNode(new NodeId(i, 3));
            }
            Assert.That(first.Generation, Is.EqualTo(initial));
            Assert.That(second.Generation, Is.EqualTo(otherInitial));

            cache.InvalidateNode(encoding);
            Assert.That(first.Generation, Is.GreaterThan(initial));
            Assert.That(second.Generation, Is.EqualTo(otherInitial));
            long afterEncoding = first.Generation;
            cache.InvalidateNode(other);
            Assert.That(first.Generation, Is.EqualTo(afterEncoding));
            Assert.That(second.Generation, Is.GreaterThan(otherInitial));

            long beforeClear = second.Generation;
            cache.Clear();
            Assert.That(first.Generation, Is.GreaterThan(afterEncoding));
            Assert.That(second.Generation, Is.GreaterThan(beforeClear));
            context.Verify(c => c.FetchReferencesAsync(null, type, It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// A load must track the target even if another caller started the Browse outside the load.
        /// </summary>
        [Test]
        public async Task DiscoveryTracksEncodingFromJoinedBrowseAsync()
        {
            var type = new NodeId("shared", 2);
            var encoding = new NodeId("encoding", 2);
            var response = new TaskCompletionSource<ArrayOf<ReferenceDescription>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var context = new Mock<INodeCacheContext>(MockBehavior.Strict);
            context.Setup(c => c.FetchReferencesAsync(null, type, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<ArrayOf<ReferenceDescription>>(response.Task));
            using var cache = new NodeCache(context.Object, NUnitTelemetryContext.Create());
            Task<NodeId> producer = cache.FindSuperTypeAsync(type, default).AsTask();
            using var scope = (IComplexTypeLoadScope)cache.BeginDiscovery();
            Task<NodeId> waiter = cache.FindSuperTypeAsync(type, default).AsTask();
            response.SetResult([new ReferenceDescription
            {
                ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                IsForward = true,
                NodeId = encoding
            }]);
            await Task.WhenAll(producer, waiter).ConfigureAwait(false);

            long initial = scope.Generation;
            cache.InvalidateNode(encoding);
            Assert.That(scope.Generation, Is.GreaterThan(initial));
            context.Verify(c => c.FetchReferencesAsync(null, type, It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// An invalidation before the first response must reach the load holding the pending lookup.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DiscoveryTracksInFlightInputsAsync(bool read)
        {
            var id = new NodeId("input", 2);
            var context = new Mock<INodeCacheContext>(MockBehavior.Strict);
            using var cache = new NodeCache(context.Object, NUnitTelemetryContext.Create());
            using var scope = (IComplexTypeLoadScope)cache.BeginDiscovery();
            long generation = scope.Generation;
            int calls = 0;
            context.Setup(c => c.FetchNodeAsync(null, id, NodeClass.Unspecified, false, It.IsAny<CancellationToken>()))
                .Callback(() => InvalidateOnce(true))
                .ReturnsAsync(new Node { NodeId = id });
            context.Setup(c => c.FetchReferencesAsync(null, id, It.IsAny<CancellationToken>()))
                .Callback(() => InvalidateOnce(false))
                .ReturnsAsync([]);

            if (read)
            {
                _ = await cache.GetNodeAsync(id, default).ConfigureAwait(false);
            }
            else
            {
                _ = await cache.FindSuperTypeAsync(id, default).ConfigureAwait(false);
            }

            Assert.That(scope.Generation, Is.GreaterThan(generation));
            Assert.That(calls, Is.EqualTo(2));

            void InvalidateOnce(bool isRead)
            {
                if (read == isRead && ++calls == 1)
                {
                    cache.InvalidateNode(id);
                }
            }
        }

        /// <summary>
        /// The complex type system exposes the resolver data type system dictionary as-is.
        /// </summary>
        [Test]
        public void DataTypeSystemReturnsResolverDictionary()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var mockResolver = new MockResolver();

            var typeSystem = new ComplexTypeSystem(mockResolver, telemetry);

            Assert.That(typeSystem.DataTypeSystem, Is.SameAs(mockResolver.DataTypeSystem));
            Assert.That(typeSystem.DataTypeSystem, Is.Empty);
        }

        /// <summary>
        /// Constructing with an explicit resolver and factory yields an empty type system.
        /// </summary>
        [Test]
        public void ConstructWithResolverAndFactoryInitializesEmptyCaches()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var mockResolver = new MockResolver();
            var factory = new DefaultComplexTypeFactory();

            var typeSystem = new ComplexTypeSystem(mockResolver, factory, telemetry);

            Assert.Multiple(() =>
            {
                Assert.That(typeSystem.GetDefinedTypes(), Is.Empty);
                Assert.That(typeSystem.GetDefinedDataTypeIds(), Is.Empty);
                Assert.That(factory.GetTypes(), Is.Empty);
            });
        }

        /// <summary>
        /// Registering with a null registry throws an argument null exception.
        /// </summary>
        [Test]
        public void RegisterDataTypeDefinitionsWithNullRegistryThrows()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var typeSystem = new ComplexTypeSystem(new MockResolver(), telemetry);

            ArgumentNullException exception = Assert.Throws<ArgumentNullException>(
                () => typeSystem.RegisterDataTypeDefinitions(null!));
            Assert.That(exception.ParamName, Is.EqualTo("registry"));
        }

        /// <summary>
        /// An unknown data type id resolves to an empty definition dictionary.
        /// </summary>
        [Test]
        public void GetDataTypeDefinitionsForDataTypeWithUnknownIdReturnsEmpty()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var typeSystem = new ComplexTypeSystem(new MockResolver(), telemetry);

            NodeIdDictionary<DataTypeDefinition> definitions =
                typeSystem.GetDataTypeDefinitionsForDataType(new ExpandedNodeId(12345u));

            Assert.That(definitions, Is.Empty);
        }

        /// <summary>
        /// A null data type id resolves to an empty definition dictionary.
        /// </summary>
        [Test]
        public void GetDataTypeDefinitionsForDataTypeWithNullIdReturnsEmpty()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var typeSystem = new ComplexTypeSystem(new MockResolver(), telemetry);

            NodeIdDictionary<DataTypeDefinition> definitions =
                typeSystem.GetDataTypeDefinitionsForDataType(ExpandedNodeId.Null);

            Assert.That(definitions, Is.Empty);
        }

        /// <summary>
        /// The disable flags round-trip through their setters and default to false.
        /// </summary>
        [Test]
        public void DisableFlagsRoundTripThroughSetters()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var typeSystem = new ComplexTypeSystem(new MockResolver(), telemetry);

            Assert.Multiple(() =>
            {
                Assert.That(typeSystem.DisableDataTypeDefinition, Is.False);
                Assert.That(typeSystem.DisableDataTypeDictionary, Is.False);
            });

            typeSystem.DisableDataTypeDefinition = true;
            typeSystem.DisableDataTypeDictionary = true;

            Assert.Multiple(() =>
            {
                Assert.That(typeSystem.DisableDataTypeDefinition, Is.True);
                Assert.That(typeSystem.DisableDataTypeDictionary, Is.True);
            });

            typeSystem.DisableDataTypeDefinition = false;
            typeSystem.DisableDataTypeDictionary = false;

            Assert.Multiple(() =>
            {
                Assert.That(typeSystem.DisableDataTypeDefinition, Is.False);
                Assert.That(typeSystem.DisableDataTypeDictionary, Is.False);
            });
        }

        /// <summary>
        /// Loading with both definition and dictionary support disabled returns false.
        /// </summary>
        [Test]
        public async Task LoadAsyncWithDefinitionAndDictionaryDisabledReturnsFalseAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var typeSystem = new ComplexTypeSystem(new MockResolver(), telemetry)
            {
                DisableDataTypeDefinition = true,
                DisableDataTypeDictionary = true
            };

            bool loaded = await typeSystem.LoadAsync().ConfigureAwait(false);

            Assert.That(loaded, Is.False);
        }

        /// <summary>
        /// Loading a single structure type creates it in the factory and reports its name.
        /// </summary>
        [Test]
        public async Task LoadTypeAsyncCreatesStructureTypeAndRegistersItAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            MockResolver mockResolver = CreateCarTypeResolver(
                out DataTypeNode structureNode,
                out StructureDefinition structureDefinition);
            var factory = new DefaultComplexTypeFactory();
            var typeSystem = new ComplexTypeSystem(mockResolver, factory, telemetry);

            IType loaded = (await typeSystem
                .LoadTypeAsync(structureNode.NodeId, false, true)
                .ConfigureAwait(false))!;

            var expectedId = NodeId.ToExpandedNodeId(
                structureNode.NodeId,
                mockResolver.NamespaceUris);
            var expectedName = new XmlQualifiedName("CarType", Namespaces.MockResolverUrl);
            NodeIdDictionary<DataTypeDefinition> definitions =
                typeSystem.GetDataTypeDefinitionsForDataType(structureNode.NodeId);

            Assert.Multiple(() =>
            {
                Assert.That(loaded!.XmlName, Is.EqualTo(expectedName));
                Assert.That(factory.GetTypes(), Has.Count.EqualTo(1));
                Assert.That(factory.GetTypes()[0].XmlName, Is.EqualTo(expectedName));
                Assert.That(typeSystem.GetDefinedTypes(), Has.Count.EqualTo(1));
                Assert.That(typeSystem.GetDefinedTypes(), Has.Member(expectedName));
                Assert.That(
                    typeSystem.GetDefinedDataTypeIds(),
                    Is.EqualTo([expectedId]));
                Assert.That(definitions, Has.Count.EqualTo(1));
                Assert.That(definitions[structureNode.NodeId], Is.EqualTo(structureDefinition));
            });
        }

        /// <summary>
        /// A discarded CLR type must not reserve the name for a retry or leak into the exported types.
        /// </summary>
        [TestCase(false, 1)]
        [TestCase(true, 1)]
        [TestCase(true, 3)]
        public async Task InvalidationDuringEmissionAllowsRebuildingTheSameTypeAsync(bool emit, int changes)
        {
            IComplexTypeFactory factory = emit ? new ComplexTypeBuilderFactory() : new DefaultComplexTypeFactory();
            var resolver = new EmissionResolver(factory, changes);
            _ = CreateCarTypeResolver(out DataTypeNode node, out _, resolver);
            var stale = NodeId.ToExpandedNodeId(node.References[0].TargetId.InnerNodeId, resolver.NamespaceUris);
            using var system = new ComplexTypeSystem(resolver, factory, NUnitTelemetryContext.Create());
            if (changes == 3)
            {
                await Assert.ThatAsync(
                    () => system.LoadTypeAsync(node.NodeId, throwOnError: true),
                    Throws.InstanceOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState))
                    .ConfigureAwait(false);
                Assert.That(factory.GetTypes(), Is.Empty);
                Assert.That(system.GetDefinedDataTypeIds(), Is.Empty);
            }

            IType? loaded = await system.LoadTypeAsync(node.NodeId, throwOnError: true).ConfigureAwait(false);
            Assert.That(loaded, Is.Not.Null);
            Assert.That(resolver.Changes, Is.EqualTo(changes));
            Assert.That(loaded!.XmlName, Is.EqualTo(new XmlQualifiedName("CarType", Namespaces.MockResolverUrl)));
            var current = NodeId.ToExpandedNodeId(node.References[0].TargetId.InnerNodeId, resolver.NamespaceUris);
            Assert.That(resolver.Factory.TryGetEncodeableType(stale, out _), Is.False);
            Assert.That(resolver.Factory.TryGetEncodeableType(current, out IEncodeableType? registered), Is.True);
            Assert.That(registered!.CreateInstance().BinaryEncodingId, Is.EqualTo(current));
            Assert.That(factory.GetTypes(), Has.Count.EqualTo(1));
            Assert.That(factory.GetTypes()[0].Type, Is.EqualTo(loaded.Type));
            if (emit)
            {
                Assert.That(loaded.Type, Is.Not.EqualTo(resolver.DiscardedType));
            }
        }

        /// <summary>
        /// An external decorator can forward cleanup even if the builder throws before returning a type.
        /// </summary>
        [TestCase(true, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public async Task DecoratedFactoryRetriesFailedEmissionAsync(bool emit, bool finishType)
        {
            IDiscardableTypeFactory inner = emit ? new ComplexTypeBuilderFactory() : new DefaultComplexTypeFactory();
            var resolver = new EmissionResolver(inner, 0);
            _ = CreateCarTypeResolver(out DataTypeNode node, out _, resolver);
            IComplexTypeBuilder builder = inner.Create(Namespaces.MockResolverUrl, node.NodeId.NamespaceIndex);
            var decoratedBuilder = new Mock<IComplexTypeBuilder>(MockBehavior.Strict);
            decoratedBuilder.Setup(b => b.AddStructuredType(node.BrowseName, It.IsAny<StructureDefinition>()))
                .Returns((QualifiedName name, StructureDefinition definition) =>
                {
                    IComplexTypeFieldBuilder fields = builder.AddStructuredType(name, definition);
                    if (resolver.Changes != 0)
                    {
                        return fields;
                    }
                    if (finishType)
                    {
                        _ = fields.CreateType();
                    }
                    resolver.Invalidate();
                    throw new DataTypeNotSupportedException("The model changed during emission.");
                });
            var factory = new Mock<IDiscardableTypeFactory>(MockBehavior.Strict);
            factory.Setup(f => f.Create(Namespaces.MockResolverUrl, node.NodeId.NamespaceIndex, null))
                .Returns(decoratedBuilder.Object);
            factory.Setup(f => f.GetTypes()).Returns(inner.GetTypes);
            factory.Setup(f => f.DiscardType(node.BrowseName, null))
                .Callback<QualifiedName, IEncodeableType?>(inner.DiscardType);
            factory.Setup(f => f.CommitType(node.BrowseName, It.IsAny<IEncodeableType>()))
                .Callback<QualifiedName, IEncodeableType>(inner.CommitType);
            using var system = new ComplexTypeSystem(resolver, factory.Object, NUnitTelemetryContext.Create());

            IType? loaded = await system.LoadTypeAsync(node.NodeId, throwOnError: true).ConfigureAwait(false);

            Assert.That(loaded, Is.Not.Null);
            factory.Verify(f => f.DiscardType(node.BrowseName, null), Times.Once);
            factory.Verify(f => f.CommitType(node.BrowseName, It.IsAny<IEncodeableType>()), Times.Once);
            // A subsequent attempt that fails before reserving anything must not hide the registered type.
            inner.DiscardType(node.BrowseName, null);
            Assert.That(system.GetDefinedTypes(), Is.EqualTo(new[] { loaded!.XmlName }));
            Assert.That(inner.GetTypes().Single().Type, Is.EqualTo(loaded.Type));
            var current = NodeId.ToExpandedNodeId(node.References[0].TargetId.InnerNodeId, resolver.NamespaceUris);
            Assert.That(resolver.Factory.TryGetEncodeableType(current, out IEncodeableType? type), Is.True);
            Assert.That(type!.CreateInstance().BinaryEncodingId, Is.EqualTo(current));
        }

        /// <summary>
        /// Clearing the data type cache removes loaded definitions but keeps created types.
        /// </summary>
        [Test]
        public async Task ClearDataTypeCacheRemovesLoadedDefinitionsAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            MockResolver mockResolver = CreateCarTypeResolver(
                out DataTypeNode structureNode,
                out _);
            var factory = new DefaultComplexTypeFactory();
            var typeSystem = new ComplexTypeSystem(mockResolver, factory, telemetry);

            _ = await typeSystem
                .LoadTypeAsync(structureNode.NodeId, false, true)
                .ConfigureAwait(false);
            Assert.That(typeSystem.GetDefinedDataTypeIds(), Is.Not.Empty);

            typeSystem.ClearDataTypeCache();

            Assert.Multiple(() =>
            {
                Assert.That(typeSystem.GetDefinedDataTypeIds(), Is.Empty);
                Assert.That(
                    typeSystem.GetDataTypeDefinitionsForDataType(structureNode.NodeId),
                    Is.Empty);
                Assert.That(factory.GetTypes(), Has.Count.EqualTo(1));
            });
        }

        /// <summary>
        /// Extracting definitions for a nested structure returns the dependent definitions.
        /// </summary>
        [Test]
        public async Task GetDataTypeDefinitionsForDataTypeReturnsNestedStructuresAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var mockResolver = new MockResolver();
            ushort namespaceIndex = mockResolver.NamespaceUris.GetIndexOrAppend(
                Namespaces.MockResolverUrl);
            uint nodeId = 7100;

            var innerDefinition = new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                Fields =
                [
                    new StructureField
                    {
                        Name = "Value",
                        DataType = DataTypeIds.Int32,
                        ValueRank = ValueRanks.Scalar
                    }
                ]
            };
            var innerNode = new DataTypeNode
            {
                NodeId = new NodeId(nodeId++, namespaceIndex),
                NodeClass = NodeClass.DataType,
                BrowseName = new QualifiedName("InnerType", namespaceIndex),
                DisplayName = LocalizedText.From("InnerType"),
                IsAbstract = false,
                DataTypeDefinition = new ExtensionObject(innerDefinition)
            };

            var outerDefinition = new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                Fields =
                [
                    new StructureField
                    {
                        Name = "Inner",
                        DataType = innerNode.NodeId,
                        ValueRank = ValueRanks.Scalar
                    },
                    new StructureField
                    {
                        Name = "Label",
                        DataType = DataTypeIds.String,
                        ValueRank = ValueRanks.Scalar
                    }
                ]
            };
            var outerNode = new DataTypeNode
            {
                NodeId = new NodeId(nodeId++, namespaceIndex),
                NodeClass = NodeClass.DataType,
                BrowseName = new QualifiedName("OuterType", namespaceIndex),
                DisplayName = LocalizedText.From("OuterType"),
                IsAbstract = false,
                DataTypeDefinition = new ExtensionObject(outerDefinition)
            };

            AddEncodingNodes(mockResolver, innerNode, namespaceIndex, ref nodeId);
            AddEncodingNodes(mockResolver, outerNode, namespaceIndex, ref nodeId);
            mockResolver.DataTypeNodes[innerNode.NodeId] = innerNode;
            mockResolver.DataTypeNodes[outerNode.NodeId] = outerNode;

            var typeSystem = new ComplexTypeSystem(mockResolver, telemetry);
            bool loaded = await typeSystem.LoadAsync(throwOnError: true).ConfigureAwait(false);

            NodeIdDictionary<DataTypeDefinition> definitions =
                typeSystem.GetDataTypeDefinitionsForDataType(outerNode.NodeId);

            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.True);
                Assert.That(definitions, Has.Count.EqualTo(2));
                Assert.That(definitions[outerNode.NodeId], Is.EqualTo(outerDefinition));
                Assert.That(definitions[innerNode.NodeId], Is.EqualTo(innerDefinition));
            });
        }

        /// <summary>
        /// A4-6: a structure definition with an empty field name is skipped as unsupported
        /// without failing the other structures.
        /// </summary>
        [Test]
        public async Task LoadAsyncSkipsStructureWithUnnamedFieldAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            MockResolver mockResolver = CreateCarTypeResolver(
                out DataTypeNode carNode,
                out _);
            ushort namespaceIndex = mockResolver.NamespaceUris.GetIndexOrAppend(
                Namespaces.MockResolverUrl);
            uint nodeId = 7200;

            var unnamedDefinition = new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                Fields =
                [
                    new StructureField
                    {
                        Name = string.Empty,
                        DataType = DataTypeIds.Int32,
                        ValueRank = ValueRanks.Scalar
                    }
                ]
            };
            var unnamedNode = new DataTypeNode
            {
                NodeId = new NodeId(nodeId++, namespaceIndex),
                NodeClass = NodeClass.DataType,
                BrowseName = new QualifiedName("UnnamedFieldType", namespaceIndex),
                DisplayName = LocalizedText.From("UnnamedFieldType"),
                IsAbstract = false,
                DataTypeDefinition = new ExtensionObject(unnamedDefinition)
            };
            AddEncodingNodes(mockResolver, unnamedNode, namespaceIndex, ref nodeId);
            mockResolver.DataTypeNodes[unnamedNode.NodeId] = unnamedNode;

            var factory = new DefaultComplexTypeFactory();
            var typeSystem = new ComplexTypeSystem(mockResolver, factory, telemetry);
            await typeSystem.LoadAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(
                    typeSystem.GetDefinedDataTypeIds(),
                    Is.EqualTo([NodeId.ToExpandedNodeId(carNode.NodeId, mockResolver.NamespaceUris)]));
                Assert.That(
                    typeSystem.GetDataTypeDefinitionsForDataType(unnamedNode.NodeId),
                    Is.Empty);
            });
        }

        /// <summary>
        /// T1-6: the EncodingMask of a structure with optional fields has one bit
        /// per optional field (OPC 10000-6 5.2.7), so a definition with more than
        /// 32 optional fields is skipped as unsupported instead of being loaded
        /// with fields that are silently never encoded.
        /// </summary>
        [TestCase(32, true)]
        [TestCase(33, false)]
        public async Task LoadAsyncSkipsStructureWithMoreThan32OptionalFieldsAsync(
            int optionalFields,
            bool loaded)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            MockResolver mockResolver = CreateCarTypeResolver(out _, out _);
            ushort namespaceIndex = mockResolver.NamespaceUris.GetIndexOrAppend(
                Namespaces.MockResolverUrl);
            uint nodeId = 7300;

            var definition = new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.StructureWithOptionalFields,
                Fields =
                [
                    .. Enumerable.Range(0, optionalFields).Select(i => new StructureField
                    {
                        Name = "Field" + i,
                        DataType = DataTypeIds.Int32,
                        ValueRank = ValueRanks.Scalar,
                        IsOptional = true
                    })
                ]
            };
            var node = new DataTypeNode
            {
                NodeId = new NodeId(nodeId++, namespaceIndex),
                NodeClass = NodeClass.DataType,
                BrowseName = new QualifiedName("ManyOptionalFieldsType", namespaceIndex),
                DisplayName = LocalizedText.From("ManyOptionalFieldsType"),
                IsAbstract = false,
                DataTypeDefinition = new ExtensionObject(definition)
            };
            AddEncodingNodes(mockResolver, node, namespaceIndex, ref nodeId);
            mockResolver.DataTypeNodes[node.NodeId] = node;

            var typeSystem = new ComplexTypeSystem(
                mockResolver,
                new DefaultComplexTypeFactory(),
                telemetry);
            await typeSystem.LoadAsync().ConfigureAwait(false);

            Assert.That(
                typeSystem.GetDataTypeDefinitionsForDataType(node.NodeId),
                loaded ? Is.Not.Empty : Is.Empty);
        }

        /// <summary>
        /// T1-6: the Reflection.Emit builder rejects a structure with more than 32
        /// optional fields (OPC 10000-6 5.2.7) when used directly.
        /// </summary>
        [Test]
        public void EmitBuilderRejectsMoreThan32OptionalFields()
        {
            var builder = new ComplexTypeBuilder(
                new AssemblyModule(),
                Namespaces.MockResolverUrl,
                2,
                "OptionalFieldsLimit");
            var definition = new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.StructureWithOptionalFields,
                Fields =
                [
                    .. Enumerable.Range(0, 33).Select(i => new StructureField
                    {
                        Name = "Field" + i,
                        DataType = DataTypeIds.Int32,
                        ValueRank = ValueRanks.Scalar,
                        IsOptional = true
                    })
                ]
            };

            Assert.That(
                () => builder.AddStructuredType(
                    new QualifiedName("ManyOptionalFieldsType", 2),
                    definition),
                Throws.TypeOf<DataTypeNotSupportedException>());
        }

        /// <summary>
        /// A freshly created default complex type factory exposes no types.
        /// </summary>
        [Test]
        public void DefaultComplexTypeFactoryGetTypesOnFreshFactoryReturnsEmpty()
        {
            var factory = new DefaultComplexTypeFactory();

            Assert.That(factory.GetTypes(), Is.Empty);
        }

        /// <summary>
        /// Builds a resolver that exposes a single scalar structure type named CarType.
        /// </summary>
        /// <param name="structureNode">The created structure data type node.</param>
        /// <param name="structureDefinition">The structure definition of the node.</param>
        /// <param name="resolver">An optional resolver with a controlled discovery scope.</param>
        /// <returns>The mock resolver populated with the structure and its encodings.</returns>
        private static MockResolver CreateCarTypeResolver(
            out DataTypeNode structureNode,
            out StructureDefinition structureDefinition,
            MockResolver? resolver = null)
        {
            MockResolver mockResolver = resolver ?? new MockResolver();
            ushort namespaceIndex = mockResolver.NamespaceUris.GetIndexOrAppend(
                Namespaces.MockResolverUrl);
            uint nodeId = 7000;

            structureDefinition = new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                Fields =
                [
                    new StructureField
                    {
                        Name = "Make",
                        DataType = DataTypeIds.String,
                        ValueRank = ValueRanks.Scalar
                    },
                    new StructureField
                    {
                        Name = "NoOfPassengers",
                        DataType = DataTypeIds.UInt32,
                        ValueRank = ValueRanks.Scalar
                    }
                ]
            };
            structureNode = new DataTypeNode
            {
                NodeId = new NodeId(nodeId++, namespaceIndex),
                NodeClass = NodeClass.DataType,
                BrowseName = new QualifiedName("CarType", namespaceIndex),
                DisplayName = LocalizedText.From("CarType"),
                IsAbstract = false,
                DataTypeDefinition = new ExtensionObject(structureDefinition)
            };

            AddEncodingNodes(mockResolver, structureNode, namespaceIndex, ref nodeId);
            mockResolver.DataTypeNodes[structureNode.NodeId] = structureNode;
            return mockResolver;
        }

        /// <summary>
        /// Adds the default binary and xml encoding nodes for a data type node.
        /// </summary>
        /// <param name="mockResolver">The resolver to populate.</param>
        /// <param name="dataTypeNode">The data type node that owns the encodings.</param>
        /// <param name="namespaceIndex">The namespace index of the encoding nodes.</param>
        /// <param name="nodeId">The running node identifier counter.</param>
        private static void AddEncodingNodes(
            MockResolver mockResolver,
            DataTypeNode dataTypeNode,
            ushort namespaceIndex,
            ref uint nodeId)
        {
            AddEncodingNode(
                mockResolver, dataTypeNode, BrowseNames.DefaultBinary, namespaceIndex, ref nodeId);
            AddEncodingNode(
                mockResolver, dataTypeNode, BrowseNames.DefaultXml, namespaceIndex, ref nodeId);
        }

        /// <summary>
        /// Adds a single encoding node and its HasEncoding reference to a data type node.
        /// </summary>
        /// <param name="mockResolver">The resolver to populate.</param>
        /// <param name="dataTypeNode">The data type node that owns the encoding.</param>
        /// <param name="browseName">The browse name of the encoding node.</param>
        /// <param name="namespaceIndex">The namespace index of the encoding node.</param>
        /// <param name="nodeId">The running node identifier counter.</param>
        private static void AddEncodingNode(
            MockResolver mockResolver,
            DataTypeNode dataTypeNode,
            string browseName,
            ushort namespaceIndex,
            ref uint nodeId)
        {
            var description = new ReferenceDescription
            {
                NodeId = new NodeId(nodeId++, namespaceIndex),
                ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                BrowseName = QualifiedName.From(browseName),
                DisplayName = LocalizedText.From(browseName),
                IsForward = true,
                NodeClass = NodeClass.Object
            };
            var encoding = new Node(description);
            var reference = new ReferenceNode
            {
                ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                IsInverse = false,
                TargetId = description.NodeId
            };

            mockResolver.DataTypeNodes[encoding.NodeId] = encoding;
            dataTypeNode.References += reference;
        }

        /// <summary>
        /// Changes the model on the first generation check after each new type is emitted.
        /// </summary>
        private sealed class EmissionResolver(IComplexTypeFactory factory, int changes) :
            MockResolver, IComplexTypeLoadScopeProvider, IComplexTypeLoadScope
        {
            public int Changes { get; private set; }

            public Type? DiscardedType { get; private set; }

            public long Generation
            {
                get
                {
                    if (Changes < changes &&
                        factory.GetTypes() is [.., IType emitted] &&
                        emitted.Type != DiscardedType)
                    {
                        DiscardedType = emitted.Type;
                        Invalidate();
                    }
                    return Changes;
                }
            }

            public void Invalidate()
            {
                Changes++;
                DataTypeNode node = DataTypeNodes.Values.OfType<DataTypeNode>().Single();
                node.References = [];
                uint nextId = 7100 + (uint)Changes * 2;
                AddEncodingNodes(this, node, node.NodeId.NamespaceIndex, ref nextId);
            }

            public IComplexTypeLoadScope BeginLoad()
            {
                return this;
            }

            public ValueTask PrefetchIncompleteEncodingsAsync(List<INode> types, CancellationToken ct)
            {
                return default;
            }

            public void Dispose()
            {
            }
        }
    }
}
