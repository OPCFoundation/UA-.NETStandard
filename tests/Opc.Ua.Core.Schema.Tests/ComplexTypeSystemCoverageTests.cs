// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

// The encodeable type registry and runtime stand-in APIs are experimental.
#pragma warning disable UA_NETStandard_1

namespace Opc.Ua.Schema.Tests
{
    /// <summary>
    /// Unit tests for the complex type system using an in-memory resolver.
    /// </summary>
    [TestFixture]
    [Category("Schema")]
    public class ComplexTypeSystemCoverageTests
    {
        [Test]
        [TestCase(true)]
        [TestCase(false)]
        public void DisposeReleasesTheResolverOnlyWhenOwned(bool ownsResolver)
        {
            var resolver = new Mock<IComplexTypeResolver>();
            Mock<IDisposable> disposable = resolver.As<IDisposable>();
            var system = new ComplexTypeSystem(
                resolver.Object,
                new DefaultComplexTypeFactory(),
                null!,
                ownsResolver);

            system.Dispose();

            disposable.Verify(d => d.Dispose(), ownsResolver ? Times.Once() : Times.Never());
        }

        [Test]
        public void DisposeLeavesACallerSuppliedResolverAlone()
        {
            var resolver = new Mock<IComplexTypeResolver>();
            Mock<IDisposable> disposable = resolver.As<IDisposable>();
            var system = new ComplexTypeSystem(resolver.Object, new DefaultComplexTypeFactory(), null!);

            system.Dispose();

            disposable.Verify(d => d.Dispose(), Times.Never());
        }

        [Test]
        public async Task LoadAsyncBuildsEnumAndCachesDefinition()
        {
            TestComplexTypeResolver resolver = CreateResolverWithEnumStructureAndOptionSet();
            var factory = new RecordingComplexTypeFactory();
            var system = new ComplexTypeSystem(resolver, factory, null!);

            bool loaded = await system.LoadAsync();
            NodeIdDictionary<DataTypeDefinition> dependencies = system.GetDataTypeDefinitionsForDataType(
                TestIds.EnumType);
            var registry = new DataTypeDefinitionRegistry();
            DataTypeDefinitionRegistry returnedRegistry = system.RegisterDataTypeDefinitions(registry);

            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.True);
                Assert.That(system.GetDefinedTypes().Select(t => t.Name), Does.Contain("TestEnum"));
                Assert.That(system.GetDefinedDataTypeIds(), Does.Contain(TestIds.EnumType));
                Assert.That(dependencies.Keys, Does.Contain(TestIds.EnumNodeId));
                Assert.That(returnedRegistry, Is.SameAs(registry));
                Assert.That(
                    registry.TryResolve(new ExpandedNodeId(TestIds.EnumNodeId), out UaTypeDescription? description),
                    Is.True);
                Assert.That(description!.Definition, Is.InstanceOf<EnumDefinition>());
                Assert.That(resolver.FactoryBuilder.TryGetEnumeratedType(TestIds.EnumType, out _), Is.True);
            });
        }

        [Test]
        public async Task LoadAsyncPrefetchesEncodingsInOneBatchWithoutScopedResolver()
        {
            TestComplexTypeResolver resolver = CreateResolverWithEnumStructureAndOptionSet();
            resolver.AddDataType(
                CreateStructureNode(new NodeId(7101, SchemaTestData.TestNamespaceIndex), "OtherStructure"),
                DataTypeIds.Structure);
            NodeId knownStructureId = new(7101, SchemaTestData.TestNamespaceIndex);
            resolver.FactoryBuilder.AddEncodeableType(
                NodeId.ToExpandedNodeId(knownStructureId, resolver.NamespaceUris),
                new RecordingEncodeableType(new XmlQualifiedName("KnownStructure", SchemaTestData.TestNamespace)));
            resolver.FactoryBuilder.Commit();
            var system = new ComplexTypeSystem(resolver, new RecordingComplexTypeFactory(), null!);

            bool loaded = await system.LoadAsync();

            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.True);
                Assert.That(resolver.BulkEncodingPrefetchCount, Is.EqualTo(1));
                Assert.That(resolver.PrefetchedEncodingTypeCount, Is.EqualTo(2));
                Assert.That(resolver.EncodingBrowseRequestCount, Is.EqualTo(1));
                Assert.That(resolver.PrefetchedEncodingTypes, Does.Not.Contain(knownStructureId));
            });
        }

        [Test]
        public async Task LoadNamespaceAsyncLoadsOnlyMatchingNamespaceTypes()
        {
            TestComplexTypeResolver resolver = CreateResolverWithEnumStructureAndOptionSet();
            NodeId otherNamespaceTypeId = new(7100, SchemaTestData.OtherNamespaceIndex);
            resolver.AddDataType(
                CreateEnumNode(otherNamespaceTypeId, "OtherEnum", CreateEnumDefinition("Other")),
                DataTypeIds.Enumeration);
            resolver.FactoryBuilder.AddEncodeableType(
                TestIds.StructureType,
                new RecordingEncodeableType(new XmlQualifiedName("KnownStructure", SchemaTestData.TestNamespace)));
            resolver.FactoryBuilder.Commit();
            var system = new ComplexTypeSystem(resolver, new RecordingComplexTypeFactory(), null!);

            bool loaded = await system.LoadNamespaceAsync(SchemaTestData.TestNamespace);
            bool unknownLoaded = await system.LoadNamespaceAsync("urn:missing");
            NodeIdDictionary<DataTypeDefinition> otherDefinitions = system.GetDataTypeDefinitionsForDataType(
                new ExpandedNodeId(otherNamespaceTypeId));

            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.True);
                Assert.That(resolver.BulkEncodingPrefetchCount, Is.EqualTo(1));
                Assert.That(resolver.PrefetchedEncodingTypes, Does.Not.Contain(TestIds.StructureNodeId));
                Assert.That(unknownLoaded, Is.False);
                Assert.That(system.GetDefinedDataTypeIds(), Does.Contain(TestIds.EnumType));
                Assert.That(system.GetDefinedDataTypeIds(), Does.Not.Contain(new ExpandedNodeId(otherNamespaceTypeId)));
                Assert.That(otherDefinitions, Is.Empty);
            });
        }

        [Test]
        public async Task LoadTypeAsyncReturnsNullForOptionSetWhenFallbackCannotResolve()
        {
            var resolver = new TestComplexTypeResolver();
            resolver.AddDataType(
                CreateEnumNode(TestIds.OptionSetNodeId, "SingleOptionSet", CreateEnumDefinition("Bit0", "Bit1")),
                DataTypeIds.OptionSet);
            var factory = new RecordingComplexTypeFactory();
            var system = new ComplexTypeSystem(resolver, factory, null!);

            IType? loadedType = await system.LoadTypeAsync(TestIds.OptionSetType, throwOnError: true);

            Assert.That(loadedType, Is.Null);
        }

        [Test]
        public async Task LoadTypeAsyncReturnsCachedTypeWhenSubtypeLoadingIsNotRequested()
        {
            var resolver = new TestComplexTypeResolver();
            resolver.FactoryBuilder.AddEncodeableType(
                TestIds.StructureType,
                new RecordingEncodeableType(new XmlQualifiedName("CachedStructure", SchemaTestData.TestNamespace)));
            resolver.FactoryBuilder.Commit();
            var system = new ComplexTypeSystem(resolver, new RecordingComplexTypeFactory(), null!);

            IType? loadedType = await system.LoadTypeAsync(TestIds.StructureType);

            Assert.Multiple(() =>
            {
                Assert.That(loadedType, Is.Not.Null);
                Assert.That(loadedType!.XmlName.Name, Is.EqualTo("CachedStructure"));
            });
        }

        [Test]
        public async Task LoadTypeAsyncReturnsNullOrThrowsWhenResolverFails()
        {
            var resolver = new ThrowingComplexTypeResolver();
            var system = new ComplexTypeSystem(resolver, new DefaultComplexTypeFactory(), null!);

            IType? ignored = await system.LoadTypeAsync(TestIds.StructureType);

            Assert.Multiple(() =>
            {
                Assert.That(ignored, Is.Null);
                Func<Task> throwingLoad = () => system.LoadTypeAsync(
                    TestIds.StructureType,
                    throwOnError: true);
                Assert.That(
                    throwingLoad,
                    Throws.TypeOf<ServiceResultException>());
            });
        }

        [Test]
        public async Task LoadAsyncReturnsFalseWhenBothDefinitionSourcesAreDisabled()
        {
            TestComplexTypeResolver resolver = CreateResolverWithEnumStructureAndOptionSet();
            var system = new ComplexTypeSystem(resolver, new DefaultComplexTypeFactory(), null!)
            {
                DisableDataTypeDefinition = true,
                DisableDataTypeDictionary = true
            };

            bool loaded = await system.LoadAsync();

            Assert.That(loaded, Is.False);
        }

        [Test]
        public async Task LoadAsyncCommitsAvailableDefinitionsWhenDictionaryIsDisabled()
        {
            var resolver = new TestComplexTypeResolver();
            resolver.AddDataType(
                CreateEnumNode(TestIds.EnumNodeId, "TestEnum", CreateEnumDefinition("First", "Second")),
                DataTypeIds.Enumeration);
            resolver.AddDataType(new DataTypeNode
            {
                NodeId = new NodeId(7999, SchemaTestData.TestNamespaceIndex),
                BrowseName = new QualifiedName("MissingDefinition", SchemaTestData.TestNamespaceIndex)
            }, DataTypeIds.Enumeration);
            using var system = new ComplexTypeSystem(resolver, new RecordingComplexTypeFactory(), null!)
            {
                DisableDataTypeDictionary = true
            };

            bool loaded = await system.LoadAsync(throwOnError: true).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.False);
                Assert.That(resolver.Factory.TryGetEnumeratedType(TestIds.EnumType, out _), Is.True);
            });
        }

        /// <summary>
        /// Dictionary fallback processes all structures, even for a single enum or an enum-only load.
        /// </summary>
        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, false, true)]
        public async Task DictionaryFallbackPrefetchesAllStructuresOnce(
            bool onlyEnums,
            bool singleType,
            bool changeGeneration)
        {
            var resolver = new TestComplexTypeResolver();
            NodeId enumTypeId = new(7601, SchemaTestData.TestNamespaceIndex);
            NodeId structureTypeId = new(7602, SchemaTestData.TestNamespaceIndex);
            NodeId enumDescriptionId = new(8601, SchemaTestData.TestNamespaceIndex);
            NodeId structureDescriptionId = new(8602, SchemaTestData.TestNamespaceIndex);
            resolver.AddDataType(
                new DataTypeNode
                {
                    NodeId = enumTypeId,
                    BrowseName = new QualifiedName("DictionaryEnum", SchemaTestData.TestNamespaceIndex)
                },
                DataTypeIds.Enumeration);
            resolver.AddDataType(
                new DataTypeNode
                {
                    NodeId = structureTypeId,
                    BrowseName = new QualifiedName("DictionaryStructure", SchemaTestData.TestNamespaceIndex)
                },
                DataTypeIds.Structure);
            resolver.AddDictionaryDescription(enumDescriptionId, enumTypeId);
            resolver.AddDictionaryDescription(structureDescriptionId, structureTypeId);
            resolver.DataTypeSystem[new NodeId(9600, SchemaTestData.TestNamespaceIndex)] = CreateBinaryDictionary(
                enumDescriptionId,
                structureDescriptionId);
            var factory = new RecordingComplexTypeFactory();
            var system = new ComplexTypeSystem(resolver, factory, null!)
            {
                DisableDataTypeDefinition = true
            };
            resolver.UseLoadScope = true;
            resolver.AdvanceGenerationDuringNextBulkPrefetch = changeGeneration;

            bool loaded = singleType
                ? await system.LoadTypeAsync(enumTypeId, throwOnError: true).ConfigureAwait(false) != null
                : await system.LoadAsync(onlyEnums, throwOnError: true).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.True);
                Assert.That(resolver.StructureDiscoveryCount, Is.EqualTo(1));
                Assert.That(resolver.BulkEncodingPrefetchCount, Is.EqualTo(changeGeneration ? 2 : 1));
                Assert.That(resolver.PrefetchedEncodingTypeCount, Is.EqualTo(1));
                Assert.That(resolver.PrefetchedEncodingTypes, Does.Contain(structureTypeId));
                Assert.That(factory.GetTypes().Select(t => t.XmlName.Name), Does.Contain("DictionaryEnum"));
                Assert.That(factory.GetTypes().Select(t => t.XmlName.Name), Does.Contain("DictionaryStructure"));
                Assert.That(
                    system.GetDefinedDataTypeIds(),
                    Does.Contain(NodeId.ToExpandedNodeId(enumTypeId, resolver.NamespaceUris)));
                Assert.That(
                    system.GetDefinedDataTypeIds(),
                    Does.Contain(NodeId.ToExpandedNodeId(structureTypeId, resolver.NamespaceUris)));
            });
        }

        /// <summary>
        /// Dictionary fallback prefetches structures that are already registered in the factory.
        /// </summary>
        [Test]
        public async Task DictionaryFallbackPrefetchesAlreadyRegisteredStructures()
        {
            var resolver = new TestComplexTypeResolver();
            NodeId enumTypeId = new(7601, SchemaTestData.TestNamespaceIndex);
            NodeId structureTypeId = new(7602, SchemaTestData.TestNamespaceIndex);
            NodeId enumDescriptionId = new(8601, SchemaTestData.TestNamespaceIndex);
            NodeId structureDescriptionId = new(8602, SchemaTestData.TestNamespaceIndex);
            var enumNode = new DataTypeNode
            {
                NodeId = enumTypeId,
                BrowseName = new QualifiedName("DictionaryEnum", SchemaTestData.TestNamespaceIndex)
            };
            resolver.AddDataType(enumNode, DataTypeIds.Enumeration);
            var structureNode = new DataTypeNode
            {
                NodeId = structureTypeId,
                BrowseName = new QualifiedName("DictionaryStructure", SchemaTestData.TestNamespaceIndex)
            };
            resolver.AddDataType(structureNode, DataTypeIds.Structure);
            resolver.FactoryBuilder.AddEncodeableType(
                NodeId.ToExpandedNodeId(structureTypeId, resolver.NamespaceUris),
                new RecordingEncodeableType(
                    new XmlQualifiedName("DictionaryStructure", SchemaTestData.TestNamespace)));
            resolver.FactoryBuilder.Commit();
            resolver.AddDictionaryDescription(enumDescriptionId, enumTypeId);
            resolver.AddDictionaryDescription(structureDescriptionId, structureTypeId);
            resolver.DataTypeSystem[new NodeId(9600, SchemaTestData.TestNamespaceIndex)] = CreateBinaryDictionary(
                enumDescriptionId,
                structureDescriptionId);
            resolver.UseLoadScope = true;
            using var system = new ComplexTypeSystem(resolver, new RecordingComplexTypeFactory(), null!);
            using IDisposable load = (IDisposable)CreateTypeLoad(resolver);

            bool loaded = await (Task<bool>)typeof(ComplexTypeSystem)
                .GetMethod(
                    "LoadDictionaryDataTypesAsync",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(
                    system,
                    [
                        load,
                        new List<INode> { enumNode },
                        new List<INode> { structureNode },
                        CancellationToken.None
                    ])!;

            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.True);
                Assert.That(resolver.FactoryBuilder.TryGetType(
                    NodeId.ToExpandedNodeId(structureTypeId, resolver.NamespaceUris),
                    out _), Is.True);
                Assert.That(resolver.BulkEncodingPrefetchCount, Is.EqualTo(1));
                Assert.That(resolver.PrefetchedEncodingTypes, Does.Contain(structureTypeId));
                Assert.That(resolver.KnownStructureWasPrefetched, Is.True);
            });
        }

        /// <summary>
        /// A generation change rejects stale encodings and clears cached prefetch results.
        /// </summary>
        [Test]
        public async Task TypeLoadClearsMemoizedEncodingsAfterGenerationChanges()
        {
            var resolver = new TestComplexTypeResolver();
            NodeId parentId = new(7701, SchemaTestData.TestNamespaceIndex);
            resolver.UseLoadScope = true;
            resolver.AdvanceGenerationDuringEncodingBrowse(parentId);
            using IDisposable load = (IDisposable)CreateTypeLoad(resolver);

            var parentTypeId = new ExpandedNodeId(parentId);
            object? initialLookup = await InvokeTypeLoadValueTaskAsync(
                load,
                "GetEncodingsAsync",
                parentTypeId,
                CancellationToken.None)
                .ConfigureAwait(false);
            ArrayOf<NodeId> initialEncodings = (ArrayOf<NodeId>)initialLookup!.GetType()
                .GetField("Item1")!
                .GetValue(initialLookup)!;
            object? cachedLookup = await InvokeTypeLoadValueTaskAsync(
                load,
                "GetEncodingsAsync",
                parentTypeId,
                CancellationToken.None)
                .ConfigureAwait(false);

            resolver.AdvanceGeneration();
            object? changedLookup = await InvokeTypeLoadValueTaskAsync(
                load,
                "GetEncodingsAsync",
                parentTypeId,
                CancellationToken.None)
                .ConfigureAwait(false);
            ArrayOf<NodeId> changedEncodings = (ArrayOf<NodeId>)changedLookup!.GetType()
                .GetField("Item1")!
                .GetValue(changedLookup)!;

            var structureNode = new DataTypeNode { NodeId = parentId };
            await InvokeTypeLoadValueTaskAsync(
                load,
                "PrefetchDictionaryEncodingsAsync",
                new List<INode> { structureNode },
                CancellationToken.None).ConfigureAwait(false);
            resolver.AdvanceGeneration();
            await InvokeTypeLoadValueTaskAsync(
                load,
                "PrefetchDictionaryEncodingsAsync",
                new List<INode> { structureNode },
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(resolver.Generation, Is.EqualTo(3));
                Assert.That(resolver.EncodingBrowseCount(parentId), Is.EqualTo(3));
                Assert.That(initialEncodings[0], Is.EqualTo(resolver.EncodingId(parentId, generation: 1)));
                Assert.That(changedEncodings[0], Is.EqualTo(resolver.EncodingId(parentId, generation: 2)));
                Assert.That(cachedLookup, Is.Not.Null);
                Assert.That(resolver.BulkEncodingPrefetchCount, Is.EqualTo(2));
            });
        }

        [Test]
        public async Task LoadAsyncFallsBackToEnumStringsWhenDataTypeDefinitionIsDisabled()
        {
            var resolver = new TestComplexTypeResolver();
            NodeId enumTypeId = new(7200, SchemaTestData.TestNamespaceIndex);
            resolver.AddDataType(
                new DataTypeNode
                {
                    NodeId = enumTypeId,
                    BrowseName = new QualifiedName("StringEnum", SchemaTestData.TestNamespaceIndex)
                },
                DataTypeIds.Enumeration);
            ArrayOf<LocalizedText> enumStrings = new[]
            {
                LocalizedText.From("Zero"),
                LocalizedText.From("One")
            };
            resolver.SetEnumTypeArray(enumTypeId, new Variant(enumStrings));
            var factory = new RecordingComplexTypeFactory();
            var system = new ComplexTypeSystem(resolver, factory, null!)
            {
                DisableDataTypeDefinition = true
            };

            bool loaded = await system.LoadAsync(onlyEnumTypes: true);

            Assert.Multiple(() =>
            {
                Assert.That(loaded, Is.True);
                Assert.That(system.GetDefinedDataTypeIds(), Is.Empty);
                Assert.That(factory.GetTypes(), Is.Empty);
            });
        }

        [Test]
        public void RegisterDataTypeDefinitionsRejectsNullRegistry()
        {
            var system = new ComplexTypeSystem(
                CreateResolverWithEnumStructureAndOptionSet(),
                new DefaultComplexTypeFactory(),
                null!);

            Assert.That(
                () => system.RegisterDataTypeDefinitions(null!),
                Throws.ArgumentNullException.With.Property("ParamName").EqualTo("registry"));
        }

        [Test]
        public void ClearDataTypeCacheRemovesCollectedDefinitions()
        {
            var system = new ComplexTypeSystem(
                CreateResolverWithEnumStructureAndOptionSet(),
                new DefaultComplexTypeFactory(),
                null!);

            AddCachedDefinition(system, TestIds.EnumNodeId, "CachedEnum", CreateEnumDefinition("Cached"));
            Assert.That(system.GetDefinedDataTypeIds(), Is.Not.Empty);

            system.ClearDataTypeCache();

            Assert.That(system.GetDefinedDataTypeIds(), Is.Empty);
        }

        [Test]
        public async Task InternalAddOptionSetTypeCreatesTypeAndCachesDefinition()
        {
            var resolver = new TestComplexTypeResolver();
            var factory = new RecordingComplexTypeFactory();
            var system = new ComplexTypeSystem(resolver, factory, null!);
            IComplexTypeBuilder builder = factory.Create(
                SchemaTestData.TestNamespace,
                SchemaTestData.TestNamespaceIndex);
            DataTypeNode optionSetNode = CreateEnumNode(
                TestIds.OptionSetNodeId,
                "DirectOptionSet",
                CreateEnumDefinition("Bit0", "Bit1"));

            object? optionSetType = await InvokePrivateAsync(
                system,
                "AddOptionSetTypeAsync",
                builder,
                optionSetNode,
                TestIds.OptionSetType,
                new ExpandedNodeId(new NodeId(7701, SchemaTestData.TestNamespaceIndex), SchemaTestData.TestNamespace),
                ExpandedNodeId.Null,
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(optionSetType, Is.InstanceOf<IEncodeableType>());
                Assert.That(factory.GetTypes().Select(t => t.XmlName.Name), Does.Contain("DirectOptionSet"));
                Assert.That(system.GetDefinedDataTypeIds(), Does.Contain(TestIds.OptionSetType));
            });
        }

        [Test]
        public async Task InternalAddStructuredTypeCreatesTypeAndReportsMissingDependencies()
        {
            var resolver = new TestComplexTypeResolver();
            var factory = new RecordingComplexTypeFactory();
            var system = new ComplexTypeSystem(resolver, factory, null!);
            IComplexTypeBuilder builder = factory.Create(
                SchemaTestData.TestNamespace,
                SchemaTestData.TestNamespaceIndex);
            var definition = new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.StructureWithSubtypedValues,
                Fields =
                [
                    CreateStructureField("Value", DataTypeIds.Int32),
                    CreateStructureField("Self", TestIds.StructureNodeId)
                ]
            };

            object? createdResult = await InvokePrivateAsync(
                system,
                "AddStructuredTypeAsync",
                builder,
                definition,
                new QualifiedName("DirectStructure", SchemaTestData.TestNamespaceIndex),
                TestIds.StructureType,
                new ExpandedNodeId(new NodeId(7702, SchemaTestData.TestNamespaceIndex), SchemaTestData.TestNamespace),
                ExpandedNodeId.Null,
                CancellationToken.None);
            var missingDefinition = new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                Fields =
                [
                    CreateStructureField("Missing", new NodeId(7999, SchemaTestData.TestNamespaceIndex))
                ]
            };
            object? missingResult = await InvokePrivateAsync(
                system,
                "AddStructuredTypeAsync",
                builder,
                missingDefinition,
                new QualifiedName("MissingStructure", SchemaTestData.TestNamespaceIndex),
                new ExpandedNodeId(new NodeId(7998, SchemaTestData.TestNamespaceIndex), SchemaTestData.TestNamespace),
                ExpandedNodeId.Null,
                ExpandedNodeId.Null,
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(GetTupleItem<IEncodeableType>(createdResult, "Item1"), Is.Not.Null);
                Assert.That(GetTupleItem<object>(createdResult, "Item2"), Is.Null);
                Assert.That(GetTupleItem<IEncodeableType>(missingResult, "Item1"), Is.Null);
                Assert.That(GetTupleItem<List<ExpandedNodeId>>(missingResult, "Item2"), Has.Count.EqualTo(1));
                Assert.That(factory.GetTypes().Select(t => t.XmlName.Name), Does.Contain("DirectStructure"));
            });
        }

        /// <summary>
        /// S1-18: resolving a field of a custom simple subtype must not rewrite the
        /// declared DataType in the definition owned by the DataType node.
        /// </summary>
        [Test]
        public async Task InternalAddStructuredTypeDoesNotMutateDeclaredDefinition()
        {
            var resolver = new TestComplexTypeResolver();
            var myString = new NodeId(7801, SchemaTestData.TestNamespaceIndex);
            resolver.AddDataType(
                new DataTypeNode
                {
                    NodeId = myString,
                    BrowseName = new QualifiedName("MyString", SchemaTestData.TestNamespaceIndex)
                },
                DataTypeIds.String);
            var factory = new RecordingComplexTypeFactory();
            var system = new ComplexTypeSystem(resolver, factory, null!);
            IComplexTypeBuilder builder = factory.Create(
                SchemaTestData.TestNamespace,
                SchemaTestData.TestNamespaceIndex);
            var definition = new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                Fields = [CreateStructureField("Text", myString)]
            };

            object? result = await InvokePrivateAsync(
                system,
                "AddStructuredTypeAsync",
                builder,
                definition,
                new QualifiedName("SubtypedFieldStructure", SchemaTestData.TestNamespaceIndex),
                new ExpandedNodeId(new NodeId(7802, SchemaTestData.TestNamespaceIndex), SchemaTestData.TestNamespace),
                ExpandedNodeId.Null,
                ExpandedNodeId.Null,
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(GetTupleItem<IEncodeableType>(result, "Item1"), Is.Not.Null);
                Assert.That(definition.Fields[0].DataType, Is.EqualTo(myString));
            });
        }

        /// <summary>
        /// S1-17: supertype walks terminate on a cyclic HasSubtype hierarchy from the server.
        /// </summary>
        [Test]
        [CancelAfter(30000)]
        public async Task SuperTypeWalksTerminateOnCyclicHierarchy()
        {
            // [CancelAfter] only cancels the test's token: the walks observe
            // it, so a regression that spins fails the test instead of hanging.
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;
            var resolver = new TestComplexTypeResolver();
            var first = new NodeId(7811, SchemaTestData.TestNamespaceIndex);
            var second = new NodeId(7812, SchemaTestData.TestNamespaceIndex);
            var firstNode = new DataTypeNode
            {
                NodeId = first,
                BrowseName = new QualifiedName("CycleA", SchemaTestData.TestNamespaceIndex)
            };
            resolver.AddDataType(firstNode, second);
            resolver.AddDataType(
                new DataTypeNode
                {
                    NodeId = second,
                    BrowseName = new QualifiedName("CycleB", SchemaTestData.TestNamespaceIndex)
                },
                first);
            var system = new ComplexTypeSystem(resolver, new RecordingComplexTypeFactory(), null!);

            object? isOptionSet = await InvokePrivateAsync(
                system,
                "IsOptionSetSubtypeAsync",
                new ExpandedNodeId(first),
                ct);

            Assert.That(isOptionSet, Is.False);
            Assert.That(
                () => InvokePrivateAsync(
                    system,
                    "AddEnumerationOrStructureTypeAsync",
                    firstNode,
                    new List<INode>(),
                    new List<INode>(),
                    ct),
                Throws.InstanceOf<ServiceResultException>());
        }

        [Test]
        public void InternalGetStructureDefinitionValidatesRequiredMembers()
        {
            StructureDefinition validDefinition = CreateStructureDefinitionForValidation(
                DataTypeIds.Structure,
                ValueRanks.Scalar,
                "Value");
            StructureDefinition missingBaseType = CreateStructureDefinitionForValidation(
                NodeId.Null,
                ValueRanks.Scalar,
                "Value");
            StructureDefinition missingFieldDataType = CreateStructureDefinitionForValidation(
                DataTypeIds.Structure,
                ValueRanks.Scalar,
                "Value");
            missingFieldDataType.Fields[0].DataType = NodeId.Null;
            StructureDefinition missingFieldName = CreateStructureDefinitionForValidation(
                DataTypeIds.Structure,
                ValueRanks.Scalar,
                null);
            StructureDefinition invalidValueRank = CreateStructureDefinitionForValidation(
                DataTypeIds.Structure,
                ValueRanks.Any,
                "Value");

            Assert.Multiple(() =>
            {
                Assert.That(InvokeGetStructureDefinition(validDefinition), Is.SameAs(validDefinition));
                Assert.That(InvokeGetStructureDefinition(missingBaseType), Is.Null);
                Assert.That(InvokeGetStructureDefinition(missingFieldDataType), Is.Null);
                Assert.That(InvokeGetStructureDefinition(missingFieldName), Is.Null);
                Assert.That(InvokeGetStructureDefinition(invalidValueRank), Is.Null);
                Assert.That(InvokeGetStructureDefinition(null), Is.Null);
            });
        }

        [Test]
        public void DefaultComplexTypeFactoryCreatesEnumOptionSetStructureAndUnionTypes()
        {
            var factory = new DefaultComplexTypeFactory();
            IComplexTypeBuilder builder = factory.Create(SchemaTestData.TestNamespace, SchemaTestData.TestNamespaceIndex);

            IEnumeratedType enumType = builder.AddEnumType(
                new QualifiedName("FactoryEnum", SchemaTestData.TestNamespaceIndex),
                CreateEnumDefinition("A", "B"));
            IEncodeableType optionSetType = builder.AddOptionSetType(
                new QualifiedName("FactoryOptionSet", SchemaTestData.TestNamespaceIndex),
                new ExpandedNodeId(new NodeId(7301, SchemaTestData.TestNamespaceIndex), SchemaTestData.TestNamespace),
                new ExpandedNodeId(new NodeId(7302, SchemaTestData.TestNamespaceIndex), SchemaTestData.TestNamespace),
                ExpandedNodeId.Null,
                CreateEnumDefinition("Bit0"));
            IEncodeableType structureType = CreateDefaultStructureType(
                builder,
                "FactoryStructure",
                StructureType.Structure,
                BuiltInType.Int32);
            IEncodeableType optionalStructureType = CreateDefaultStructureType(
                builder,
                "FactoryOptionalStructure",
                StructureType.StructureWithOptionalFields,
                BuiltInType.String,
                optional: true);
            IEncodeableType unionType = CreateDefaultStructureType(
                builder,
                "FactoryUnion",
                StructureType.Union,
                BuiltInType.Boolean);

            Assert.Multiple(() =>
            {
                Assert.That(enumType.XmlName.Name, Is.EqualTo("FactoryEnum"));
                Assert.That(optionSetType.XmlName.Name, Is.EqualTo("FactoryOptionSet"));
                Assert.That(structureType.XmlName.Name, Is.EqualTo("FactoryStructure"));
                Assert.That(optionalStructureType.XmlName.Name, Is.EqualTo("FactoryOptionalStructure"));
                Assert.That(unionType.XmlName.Name, Is.EqualTo("FactoryUnion"));
                Assert.That(factory.GetTypes().Select(t => t.XmlName.Name), Does.Contain("FactoryEnum"));
                Assert.That(factory.GetTypes().Select(t => t.XmlName.Name), Does.Contain("FactoryUnion"));
            });
        }

        [Test]
        public void DataDictionaryCoversLookupAndValidationPaths()
        {
            NodeId enumDescriptionId = new(8801, SchemaTestData.TestNamespaceIndex);
            NodeId structureDescriptionId = new(8802, SchemaTestData.TestNamespaceIndex);
            DataDictionary binaryDictionary = CreateBinaryDictionary(enumDescriptionId, structureDescriptionId);
            DataDictionary xmlDictionary = CreateDictionaryWithTypeSystem(new NodeId(Objects.XmlSchema_TypeSystem));

            InvokeValidate(binaryDictionary, InvalidDictionaryBytes, throwOnError: false);
            InvokeValidate(xmlDictionary, InvalidDictionaryBytes, throwOnError: false);

            Assert.Multiple(() =>
            {
                Assert.That(binaryDictionary.Contains(enumDescriptionId), Is.True);
                Assert.That(binaryDictionary.Contains(new NodeId(9999, SchemaTestData.TestNamespaceIndex)), Is.False);
                Assert.That(binaryDictionary.GetSchema(new NodeId(9999, SchemaTestData.TestNamespaceIndex)), Is.Null);
                // a dictionary that failed to parse has no schema (and must not throw).
                Assert.That(binaryDictionary.GetSchema(NodeId.Null), Is.Null);
                Assert.That(binaryDictionary.GetSchema(enumDescriptionId), Is.Null);
                Assert.That(xmlDictionary.GetSchema(NodeId.Null), Is.Null);
                Assert.That(
                    () => InvokeValidate(binaryDictionary, InvalidDictionaryBytes, throwOnError: true),
                    Throws.TypeOf<System.Reflection.TargetInvocationException>());
            });
        }

        /// <summary>
        /// A server chooses the XML dictionary a client loads. A long base type
        /// chain must not reach the schema compiler, which would overflow the
        /// stack and end the process.
        /// </summary>
        [Test]
        public void XmlDataDictionaryWithBaseTypeChainIsNotCompiled()
        {
            DataDictionary xmlDictionary = CreateDictionaryWithTypeSystem(new NodeId(Objects.XmlSchema_TypeSystem));
            byte[] schema = System.Text.Encoding.UTF8.GetBytes(
                XmlSchemaValidatorCoverageTests.CreateBaseTypeChainSchema(20000));

            InvokeValidate(xmlDictionary, schema, throwOnError: true);

            Assert.That(xmlDictionary.GetSchema(NodeId.Null), Does.Contain("c20000"));
        }

        private static TestComplexTypeResolver CreateResolverWithEnumStructureAndOptionSet()
        {
            var resolver = new TestComplexTypeResolver();
            resolver.AddDataType(
                CreateEnumNode(TestIds.EnumNodeId, "TestEnum", CreateEnumDefinition("First", "Second")),
                DataTypeIds.Enumeration);
            resolver.AddDataType(
                CreateStructureNode(TestIds.StructureNodeId),
                DataTypeIds.Structure);
            resolver.AddDataType(
                CreateEnumNode(TestIds.OptionSetNodeId, "TestOptionSet", CreateEnumDefinition("Bit0", "Bit1")),
                DataTypeIds.OptionSet);
            return resolver;
        }

        private static DataTypeNode CreateEnumNode(
            NodeId nodeId,
            string browseName,
            EnumDefinition enumDefinition)
        {
            return new DataTypeNode
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName(browseName, nodeId.NamespaceIndex),
                DataTypeDefinition = new ExtensionObject(enumDefinition)
            };
        }

        private static DataTypeNode CreateStructureNode(NodeId nodeId, string browseName = "TestStructure")
        {
            var definition = new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                Fields =
                [
                    CreateStructureField("Counter", DataTypeIds.Int32),
                    CreateStructureField("State", TestIds.EnumNodeId)
                ]
            };
            return new DataTypeNode
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName(browseName, nodeId.NamespaceIndex),
                DataTypeDefinition = new ExtensionObject(definition)
            };
        }

        private static StructureField CreateStructureField(string name, NodeId dataType)
        {
            return new StructureField
            {
                Name = name,
                DataType = dataType,
                ValueRank = ValueRanks.Scalar
            };
        }

        private static IEncodeableType CreateDefaultStructureType(
            IComplexTypeBuilder builder,
            string name,
            StructureType structureType,
            BuiltInType fieldBuiltInType,
            bool optional = false)
        {
            StructureDefinition definition = new()
            {
                StructureType = structureType,
                Fields =
                [
                    new StructureField
                    {
                        Name = "Value",
                        DataType = DataTypeIds.Int32,
                        ValueRank = ValueRanks.Scalar,
                        IsOptional = optional
                    }
                ]
            };
            IComplexTypeFieldBuilder fieldBuilder = builder.AddStructuredType(
                new QualifiedName(name, SchemaTestData.TestNamespaceIndex),
                definition);
            fieldBuilder.AddTypeIdAttribute(
                new ExpandedNodeId(new NodeId(7401, SchemaTestData.TestNamespaceIndex), SchemaTestData.TestNamespace),
                new ExpandedNodeId(new NodeId(7402, SchemaTestData.TestNamespaceIndex), SchemaTestData.TestNamespace),
                ExpandedNodeId.Null);
            fieldBuilder.AddField(
                definition.Fields[0],
                new BuiltInFieldType(fieldBuiltInType),
                1,
                allowSubTypes: optional);
            return fieldBuilder.CreateType();
        }

        private static StructureDefinition CreateStructureDefinitionForValidation(
            NodeId baseDataType,
            int valueRank,
            string? fieldName)
        {
            return new StructureDefinition
            {
                BaseDataType = baseDataType,
                DefaultEncodingId = new NodeId(7801, SchemaTestData.TestNamespaceIndex),
                StructureType = StructureType.Structure,
                Fields =
                [
                    new StructureField
                    {
                        Name = fieldName,
                        DataType = DataTypeIds.Int32,
                        ValueRank = valueRank
                    }
                ]
            };
        }

        private static StructureDefinition? InvokeGetStructureDefinition(StructureDefinition? definition)
        {
            var node = new DataTypeNode
            {
                NodeId = new NodeId(7800, SchemaTestData.TestNamespaceIndex),
                BrowseName = new QualifiedName("ValidationNode", SchemaTestData.TestNamespaceIndex)
            };
            if (definition != null)
            {
                node.DataTypeDefinition = new ExtensionObject(definition);
            }

            return (StructureDefinition?)typeof(ComplexTypeSystem)
                .GetMethod(
                    "GetStructureDefinition",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(null, [node]);
        }

        private static async Task<object?> InvokePrivateAsync(
            ComplexTypeSystem system,
            string methodName,
            params object?[] arguments)
        {
            object task = typeof(ComplexTypeSystem)
                .GetMethod(
                    methodName,
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(system, arguments)!;
            await ((Task)task).ConfigureAwait(false);
            return task.GetType().GetProperty("Result")!.GetValue(task);
        }

        private static object CreateTypeLoad(IComplexTypeResolver resolver)
        {
            Type typeLoadType = typeof(ComplexTypeSystem).GetNestedType(
                "TypeLoad",
                System.Reflection.BindingFlags.NonPublic)!;
            return typeLoadType.GetConstructor(
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic,
                binder: null,
                [typeof(IComplexTypeResolver)],
                modifiers: null)!.Invoke([resolver]);
        }

        private static async Task<object?> InvokeTypeLoadValueTaskAsync(
            object typeLoad,
            string methodName,
            params object?[] arguments)
        {
            System.Reflection.MethodInfo method = typeLoad.GetType()
                .GetMethod(
                    methodName,
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)!;
            object valueTask = method.Invoke(typeLoad, arguments)!;
            if (method.ReturnType.IsGenericType)
            {
                Task task = (Task)valueTask.GetType().GetMethod("AsTask")!.Invoke(valueTask, null)!;
                await task.ConfigureAwait(false);
                Type taskType = typeof(Task<>).MakeGenericType(method.ReturnType.GetGenericArguments()[0]);
                return taskType.GetProperty("Result")!.GetValue(task);
            }
            Task nonGenericTask = (Task)valueTask.GetType().GetMethod("AsTask")!.Invoke(valueTask, null)!;
            await nonGenericTask.ConfigureAwait(false);
            return null;
        }

        private static T? GetTupleItem<T>(object? tuple, string itemName)
            where T : class
        {
            return (T?)tuple?.GetType().GetField(itemName)!.GetValue(tuple);
        }

        private static readonly byte[] InvalidDictionaryBytes = [1, 2, 3];

        private static EnumDefinition CreateEnumDefinition(params string[] names)
        {
            var fields = new EnumField[names.Length];
            for (int index = 0; index < names.Length; index++)
            {
                fields[index] = new EnumField
                {
                    Name = names[index],
                    Value = index
                };
            }
            return new EnumDefinition { Fields = fields };
        }

        private static DataDictionary CreateBinaryDictionary(
            NodeId enumDescriptionId,
            NodeId structureDescriptionId)
        {
            var dictionary = (DataDictionary)Activator.CreateInstance(typeof(DataDictionary), nonPublic: true)!;
            SetInternalProperty(dictionary, nameof(DataDictionary.Name), "CoverageDictionary");
            SetInternalProperty(
                dictionary,
                nameof(DataDictionary.TypeSystemId),
                new NodeId(Objects.OPCBinarySchema_TypeSystem));
            SetInternalProperty(
                dictionary,
                nameof(DataDictionary.DataTypes),
                new NodeIdDictionary<QualifiedName>
                {
                    [enumDescriptionId] = new QualifiedName("DictionaryEnum", SchemaTestData.TestNamespaceIndex),
                    [structureDescriptionId] = new QualifiedName(
                        "DictionaryStructure",
                        SchemaTestData.TestNamespaceIndex)
                });
            SetInternalProperty(
                dictionary,
                nameof(DataDictionary.TypeDictionary),
                new Schema.Binary.TypeDictionary
                {
                    TargetNamespace = SchemaTestData.TestNamespace,
                    Items =
                    [
                        new Schema.Binary.EnumeratedType
                        {
                            Name = "DictionaryEnum",
                            EnumeratedValue =
                            [
                                new Schema.Binary.EnumeratedValue { Name = "Zero", Value = 0 },
                                new Schema.Binary.EnumeratedValue { Name = "One", Value = 1 }
                            ]
                        },
                        new Schema.Binary.StructuredType
                        {
                            Name = "DictionaryStructure",
                            QName = new XmlQualifiedName("DictionaryStructure", SchemaTestData.TestNamespace),
                            Field =
                            [
                                new Schema.Binary.FieldType
                                {
                                    Name = "Value",
                                    TypeName = new XmlQualifiedName("Int32", Namespaces.OpcUa)
                                }
                            ]
                        }
                    ]
                });
            return dictionary;
        }

        private static DataDictionary CreateDictionaryWithTypeSystem(NodeId typeSystemId)
        {
            var dictionary = (DataDictionary)Activator.CreateInstance(typeof(DataDictionary), nonPublic: true)!;
            SetInternalProperty(dictionary, nameof(DataDictionary.TypeSystemId), typeSystemId);
            SetInternalProperty(dictionary, nameof(DataDictionary.DataTypes), new NodeIdDictionary<QualifiedName>());
            return dictionary;
        }

        private static void InvokeValidate(
            DataDictionary dictionary,
            byte[] bytes,
            bool throwOnError)
        {
            typeof(DataDictionary)
                .GetMethod(
                    "Validate",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    null,
                    [typeof(byte[]), typeof(bool), typeof(ILogger)],
                    null)!
                .Invoke(dictionary, [bytes, throwOnError, NullLogger.Instance]);
        }

        private static void SetInternalProperty<T>(
            DataDictionary dictionary,
            string propertyName,
            T value)
        {
            typeof(DataDictionary).GetProperty(propertyName)!.SetValue(dictionary, value);
        }

        private static void AddCachedDefinition(
            ComplexTypeSystem system,
            NodeId nodeId,
            string browseName,
            DataTypeDefinition definition)
        {
            typeof(ComplexTypeSystem)
                .GetMethod("AddDataTypeDefinitionToCache", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .Invoke(system, [nodeId, new QualifiedName(browseName, nodeId.NamespaceIndex), definition]);
        }

        private static class TestIds
        {
            public static readonly NodeId EnumNodeId = new(7001, SchemaTestData.TestNamespaceIndex);

            public static readonly NodeId StructureNodeId = new(7002, SchemaTestData.TestNamespaceIndex);

            public static readonly NodeId OptionSetNodeId = new(7003, SchemaTestData.TestNamespaceIndex);

            public static readonly ExpandedNodeId EnumType = new(
                EnumNodeId,
                SchemaTestData.TestNamespace);

            public static readonly ExpandedNodeId StructureType = new(
                StructureNodeId,
                SchemaTestData.TestNamespace);

            public static readonly ExpandedNodeId OptionSetType = new(
                OptionSetNodeId,
                SchemaTestData.TestNamespace);
        }

        private sealed class TestComplexTypeResolver :
            IComplexTypeResolver,
            IComplexTypeLoadScopeProvider
        {
            public TestComplexTypeResolver()
            {
                NamespaceUris.Append(SchemaTestData.TestNamespace);
                NamespaceUris.Append(SchemaTestData.OtherNamespace);
                FactoryBuilder = Factory.Builder;
                m_superTypes[DataTypeIds.OptionSet] = DataTypeIds.Structure;
                m_superTypes[DataTypeIds.Structure] = DataTypeIds.BaseDataType;
                m_superTypes[DataTypeIds.Enumeration] = DataTypeIds.BaseDataType;
                m_superTypes[DataTypeIds.Int32] = DataTypeIds.Int32;
            }

            public NamespaceTable NamespaceUris { get; } = new();

            public IEncodeableFactory Factory { get; } = EncodeableFactory.Create();

            public IEncodeableFactoryBuilder FactoryBuilder { get; }

            public NodeIdDictionary<DataDictionary> DataTypeSystem { get; } = [];

            public int BulkEncodingPrefetchCount { get; private set; }

            public int StructureDiscoveryCount { get; private set; }

            public long Generation => Volatile.Read(ref m_generation);

            public int EncodingBrowseRequestCount { get; private set; }

            public bool KnownStructureWasPrefetched { get; private set; }

            public int PrefetchedEncodingTypeCount => m_prefetchedEncodingTypes.Count;

            public IEnumerable<NodeId> PrefetchedEncodingTypes => m_prefetchedEncodingTypes;

            public bool UseLoadScope { get; set; }

            public bool AdvanceGenerationDuringNextBulkPrefetch { get; set; }

            public void AdvanceGenerationDuringEncodingBrowse(NodeId nodeId)
            {
                m_generationChangeNodeId = nodeId;
            }

            public void AdvanceGeneration()
            {
                _ = Interlocked.Increment(ref m_generation);
            }

            public int EncodingBrowseCount(NodeId nodeId)
            {
                return m_encodingBrowseCounts.TryGetValue(nodeId, out int count) ? count : 0;
            }

            public NodeId EncodingId(NodeId nodeId, long generation)
            {
                _ = nodeId.TryGetValue(out uint identifier);
                return new NodeId(50000 + ((uint)generation * 10000) + identifier, nodeId.NamespaceIndex);
            }

            IComplexTypeLoadScope? IComplexTypeLoadScopeProvider.BeginLoad()
            {
                return UseLoadScope ? new TestLoadScope(this) : null;
            }

            public void AddDataType(DataTypeNode node, NodeId superType)
            {
                m_nodes[node.NodeId] = node;
                m_superTypes[node.NodeId] = superType;
            }

            public void SetEnumTypeArray(NodeId nodeId, Variant value)
            {
                m_enumTypeArrays[nodeId] = value;
            }

            public void AddDictionaryDescription(NodeId descriptionId, NodeId dataTypeId)
            {
                m_dictionaryDescriptions[descriptionId] = dataTypeId;
            }

            public Task<IReadOnlyDictionary<NodeId, DataDictionary>> LoadDataTypeSystem(
                NodeId dataTypeSystem = default,
                CancellationToken ct = default)
            {
                return Task.FromResult<IReadOnlyDictionary<NodeId, DataDictionary>>(DataTypeSystem);
            }

            public Task<(
                ExpandedNodeId typeId,
                ExpandedNodeId encodingId,
                DataTypeNode? dataTypeNode
            )> BrowseTypeIdsForDictionaryComponentAsync(
                ExpandedNodeId nodeId,
                CancellationToken ct = default)
            {
                NodeId localNodeId = ExpandedNodeId.ToNodeId(nodeId, NamespaceUris);
                NodeId dataTypeId = m_dictionaryDescriptions.TryGetValue(localNodeId, out NodeId mappedId)
                    ? mappedId
                    : localNodeId;
                m_nodes.TryGetValue(dataTypeId, out DataTypeNode? dataTypeNode);
                var typeId = NodeId.ToExpandedNodeId(dataTypeId, NamespaceUris);
                var encodingId = new ExpandedNodeId(new NodeId(50000, dataTypeId.NamespaceIndex));
                return Task.FromResult((typeId, encodingId, dataTypeNode));
            }

            public Task<ArrayOf<NodeId>> BrowseForEncodingsAsync(
                ArrayOf<ExpandedNodeId> nodeIds,
                string[] supportedEncodings,
                CancellationToken ct = default)
            {
                BulkEncodingPrefetchCount++;
                EncodingBrowseRequestCount++;
                foreach (ExpandedNodeId nodeId in nodeIds)
                {
                    NodeId localId = ExpandedNodeId.ToNodeId(nodeId, NamespaceUris);
                    m_prefetchedEncodingTypes.Add(localId);
                    if (m_nodes.TryGetValue(localId, out DataTypeNode? typeNode) &&
                        typeNode.BrowseName.Name == "DictionaryStructure" &&
                        FactoryBuilder.TryGetType(NodeId.ToExpandedNodeId(localId, NamespaceUris), out _))
                    {
                        KnownStructureWasPrefetched = true;
                    }
                }
                if (AdvanceGenerationDuringNextBulkPrefetch)
                {
                    AdvanceGenerationDuringNextBulkPrefetch = false;
                    _ = Interlocked.Increment(ref m_generation);
                }
                return Task.FromResult<ArrayOf<NodeId>>([]);
            }

            public Task<(
                ArrayOf<NodeId> encodings,
                ExpandedNodeId binaryEncodingId,
                ExpandedNodeId xmlEncodingId
            )> BrowseForEncodingsAsync(
                ExpandedNodeId nodeId,
                string[] supportedEncodings,
                CancellationToken ct = default)
            {
                NodeId localNodeId = ExpandedNodeId.ToNodeId(nodeId, NamespaceUris);
                m_encodingBrowseCounts.TryGetValue(localNodeId, out int count);
                m_encodingBrowseCounts[localNodeId] = count + 1;
                if (!m_prefetchedEncodingTypes.Contains(localNodeId))
                {
                    EncodingBrowseRequestCount++;
                }
                Assert.That(localNodeId.TryGetValue(out uint _), Is.True);
                long generation = Generation;
                NodeId binaryEncoding = EncodingId(localNodeId, generation);
                _ = localNodeId.TryGetValue(out uint identifier);
                var xmlEncoding = new NodeId(60000 + ((uint)generation * 10000) + identifier,
                    localNodeId.NamespaceIndex);
                ArrayOf<NodeId> encodings = new[] { binaryEncoding, xmlEncoding };
                if (localNodeId == m_generationChangeNodeId && !m_generationWasChanged)
                {
                    m_generationWasChanged = true;
                    _ = Interlocked.Increment(ref m_generation);
                }
                return Task.FromResult((
                    encodings,
                    NodeId.ToExpandedNodeId(binaryEncoding, NamespaceUris),
                    NodeId.ToExpandedNodeId(xmlEncoding, NamespaceUris)));
            }

            public Task<ArrayOf<INode>> LoadDataTypesAsync(
                ExpandedNodeId dataType,
                bool nestedSubTypes = false,
                bool addRootNode = false,
                bool filterUATypes = true,
                CancellationToken ct = default)
            {
                NodeId requestedType = ExpandedNodeId.ToNodeId(dataType, NamespaceUris);
                var result = new List<INode>();

                if (requestedType == DataTypeIds.Structure)
                {
                    StructureDiscoveryCount++;
                }

                if (addRootNode && m_nodes.TryGetValue(requestedType, out DataTypeNode? rootNode))
                {
                    result.Add(rootNode);
                }

                foreach (DataTypeNode node in m_nodes.Values)
                {
                    if (IsSubtypeOf(node.NodeId, requestedType) &&
                        (!filterUATypes || node.NodeId.NamespaceIndex != 0))
                    {
                        result.Add(node);
                    }
                }

                return Task.FromResult<ArrayOf<INode>>(result.ToArray());
            }

            public Task<INode?> FindAsync(ExpandedNodeId nodeId, CancellationToken ct = default)
            {
                m_nodes.TryGetValue(ExpandedNodeId.ToNodeId(nodeId, NamespaceUris), out DataTypeNode? node);
                return Task.FromResult<INode?>(node);
            }

            public Task<Variant> GetEnumTypeArrayAsync(
                ExpandedNodeId nodeId,
                CancellationToken ct = default)
            {
                NodeId localNodeId = ExpandedNodeId.ToNodeId(nodeId, NamespaceUris);
                return Task.FromResult(m_enumTypeArrays.TryGetValue(localNodeId, out Variant value) ? value : default);
            }

            public Task<NodeId> FindSuperTypeAsync(NodeId typeId, CancellationToken ct = default)
            {
                return Task.FromResult(m_superTypes.TryGetValue(typeId, out NodeId superType) ? superType : NodeId.Null);
            }

            private sealed class TestLoadScope : IComplexTypeLoadScope
            {
                public TestLoadScope(TestComplexTypeResolver owner)
                {
                    m_owner = owner;
                }

                public long Generation => m_owner.Generation;

                public void Dispose()
                {
                }

                private readonly TestComplexTypeResolver m_owner;
            }

            private bool IsSubtypeOf(NodeId candidate, NodeId requestedType)
            {
                NodeId current = candidate;
                while (m_superTypes.TryGetValue(current, out NodeId superType))
                {
                    if (superType == requestedType)
                    {
                        return true;
                    }
                    current = superType;
                }
                return false;
            }

            private readonly Dictionary<NodeId, DataTypeNode> m_nodes = [];
            private readonly Dictionary<NodeId, NodeId> m_superTypes = [];
            private readonly Dictionary<NodeId, Variant> m_enumTypeArrays = [];
            private readonly Dictionary<NodeId, NodeId> m_dictionaryDescriptions = [];
            private readonly Dictionary<NodeId, int> m_encodingBrowseCounts = [];
            private readonly HashSet<NodeId> m_prefetchedEncodingTypes = [];
            private NodeId m_generationChangeNodeId = NodeId.Null;
            private long m_generation;
            private bool m_generationWasChanged;
        }

        private sealed class RecordingComplexTypeFactory : IComplexTypeFactory
        {
            public IComplexTypeBuilder Create(
                string targetNamespace,
                int targetNamespaceIndex,
                string? moduleName = null)
            {
                return new RecordingComplexTypeBuilder(this, targetNamespace, targetNamespaceIndex);
            }

            public IReadOnlyList<IType> GetTypes()
            {
                return m_types;
            }

            public void AddType(IType type)
            {
                m_types.Add(type);
            }

            private readonly List<IType> m_types = [];
        }

        private sealed class BuiltInFieldType : IBuiltInType
        {
            public BuiltInFieldType(BuiltInType builtInType)
            {
                BuiltInType = builtInType;
            }

            public Type Type => typeof(int);

            public XmlQualifiedName XmlName => new(BuiltInType.ToString(), Namespaces.OpcUa);

            public BuiltInType BuiltInType { get; }
        }

        private sealed class RecordingComplexTypeBuilder : IComplexTypeBuilder
        {
            public RecordingComplexTypeBuilder(
                RecordingComplexTypeFactory factory,
                string targetNamespace,
                int targetNamespaceIndex)
            {
                m_factory = factory;
                TargetNamespace = targetNamespace;
                TargetNamespaceIndex = targetNamespaceIndex;
            }

            public string TargetNamespace { get; }

            public int TargetNamespaceIndex { get; }

            public IEnumeratedType AddEnumType(
                QualifiedName typeName,
                EnumDefinition enumDefinition)
            {
                var type = new RecordingEnumeratedType(new XmlQualifiedName(typeName.Name, TargetNamespace));
                m_factory.AddType(type);
                return type;
            }

            public IComplexTypeFieldBuilder AddStructuredType(
                QualifiedName name,
                StructureDefinition structureDefinition)
            {
                return new RecordingComplexTypeFieldBuilder(
                    m_factory,
                    new XmlQualifiedName(name.Name, TargetNamespace),
                    structureDefinition);
            }

            public IEncodeableType AddOptionSetType(
                QualifiedName typeName,
                ExpandedNodeId typeId,
                ExpandedNodeId binaryEncodingId,
                ExpandedNodeId xmlEncodingId,
                EnumDefinition enumDefinition)
            {
                var type = new RecordingEncodeableType(new XmlQualifiedName(typeName.Name, TargetNamespace));
                m_factory.AddType(type);
                return type;
            }

            private readonly RecordingComplexTypeFactory m_factory;
        }

        private sealed class RecordingComplexTypeFieldBuilder : IComplexTypeFieldBuilder
        {
            public RecordingComplexTypeFieldBuilder(
                RecordingComplexTypeFactory factory,
                XmlQualifiedName xmlName,
                StructureDefinition definition)
            {
                m_factory = factory;
                m_xmlName = xmlName;
                m_definition = definition;
            }

            public void AddTypeIdAttribute(
                ExpandedNodeId complexTypeId,
                ExpandedNodeId binaryEncodingId,
                ExpandedNodeId xmlEncodingId)
            {
            }

            public void AddField(
                StructureField field,
                IType? fieldType,
                int order,
                bool allowSubTypes)
            {
                m_fields.Add(field.Name!);
            }

            public IEncodeableType GetStructureType()
            {
                return new RecordingEncodeableType(m_xmlName);
            }

            public IEncodeableType CreateType()
            {
                Assert.That(m_fields, Has.Count.EqualTo(m_definition.Fields.Count));
                var type = new RecordingEncodeableType(m_xmlName);
                m_factory.AddType(type);
                return type;
            }

            private readonly RecordingComplexTypeFactory m_factory;
            private readonly XmlQualifiedName m_xmlName;
            private readonly StructureDefinition m_definition;
            private readonly List<string> m_fields = [];
        }

        private sealed class RecordingEncodeableType : IEncodeableType
        {
            public RecordingEncodeableType(XmlQualifiedName xmlName)
            {
                XmlName = xmlName;
            }

            public Type Type => typeof(RecordingEncodeableType);

            public XmlQualifiedName XmlName { get; }

            public IEncodeable CreateInstance()
            {
                throw new NotSupportedException();
            }
        }

        private sealed class RecordingEnumeratedType : IEnumeratedType
        {
            public RecordingEnumeratedType(XmlQualifiedName xmlName)
            {
                XmlName = xmlName;
            }

            public Type Type => typeof(RecordingEnumeratedType);

            public EnumValue Default => default;

            public XmlQualifiedName XmlName { get; }

            public bool TryGetSymbol(int value, out string? symbol)
            {
                symbol = null;
                return false;
            }

            public bool TryGetValue(string symbol, out int value)
            {
                value = default;
                return false;
            }
        }

        private sealed class ThrowingComplexTypeResolver : IComplexTypeResolver
        {
            public NamespaceTable NamespaceUris { get; } = new();

            public IEncodeableFactoryBuilder FactoryBuilder { get; } = EncodeableFactory.Create().Builder;

            public NodeIdDictionary<DataDictionary> DataTypeSystem { get; } = [];

            public Task<IReadOnlyDictionary<NodeId, DataDictionary>> LoadDataTypeSystem(
                NodeId dataTypeSystem = default,
                CancellationToken ct = default)
            {
                throw new ServiceResultException(StatusCodes.BadUnexpectedError);
            }

            public Task<(
                ExpandedNodeId typeId,
                ExpandedNodeId encodingId,
                DataTypeNode? dataTypeNode
            )> BrowseTypeIdsForDictionaryComponentAsync(
                ExpandedNodeId nodeId,
                CancellationToken ct = default)
            {
                throw new ServiceResultException(StatusCodes.BadUnexpectedError);
            }

            public Task<ArrayOf<NodeId>> BrowseForEncodingsAsync(
                ArrayOf<ExpandedNodeId> nodeIds,
                string[] supportedEncodings,
                CancellationToken ct = default)
            {
                throw new ServiceResultException(StatusCodes.BadUnexpectedError);
            }

            public Task<(
                ArrayOf<NodeId> encodings,
                ExpandedNodeId binaryEncodingId,
                ExpandedNodeId xmlEncodingId
            )> BrowseForEncodingsAsync(
                ExpandedNodeId nodeId,
                string[] supportedEncodings,
                CancellationToken ct = default)
            {
                throw new ServiceResultException(StatusCodes.BadUnexpectedError);
            }

            public Task<ArrayOf<INode>> LoadDataTypesAsync(
                ExpandedNodeId dataType,
                bool nestedSubTypes = false,
                bool addRootNode = false,
                bool filterUATypes = true,
                CancellationToken ct = default)
            {
                throw new ServiceResultException(StatusCodes.BadUnexpectedError);
            }

            public Task<INode?> FindAsync(ExpandedNodeId nodeId, CancellationToken ct = default)
            {
                throw new ServiceResultException(StatusCodes.BadUnexpectedError);
            }

            public Task<Variant> GetEnumTypeArrayAsync(
                ExpandedNodeId nodeId,
                CancellationToken ct = default)
            {
                throw new ServiceResultException(StatusCodes.BadUnexpectedError);
            }

            public Task<NodeId> FindSuperTypeAsync(NodeId typeId, CancellationToken ct = default)
            {
                throw new ServiceResultException(StatusCodes.BadUnexpectedError);
            }
        }
    }
}
