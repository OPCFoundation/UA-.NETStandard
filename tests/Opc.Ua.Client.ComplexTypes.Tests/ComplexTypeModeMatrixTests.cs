// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;
using TestData;
using ModelTypes = TestData.DataTypeIds;
using Nodes = TestData.VariableIds;
using ReferenceNamespaces = Quickstarts.ReferenceServer.Namespaces;

namespace Opc.Ua.Client.ComplexTypes.Tests
{
    /// <summary>
    /// Read the same server-defined values through eager and session-private type systems.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [NonParallelizable]
    public sealed class ComplexTypeModeMatrixTests
    {
        public enum Mode
        {
            Full,
            Materialized,
            Explicit
        }

        [OneTimeSetUp]
        public async Task StartAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_host = new ServerFixture<InMemoryServer>(t => new InMemoryServer(t))
            {
                UriScheme = Utils.UriSchemeHttps,
                SecurityNone = true,
                AutoAccept = true,
                AllNodeManagers = true,
                OperationLimits = true
            };
            await m_host.LoadConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            ServerConfiguration config = m_host.Config.ServerConfiguration!;
            config.SecurityPolicies = config.SecurityPolicies.Filter(p => p.SecurityMode == MessageSecurityMode.None);
            // A positive port is URI metadata only: the fixture must not probe for a free port.
            InMemoryServer server = await m_host.StartAsync(port: 4843).ConfigureAwait(false);
            m_endpoint = server.GetEndpoints().ToList()
                .Single(e => e.TransportProfileUri == Profiles.HttpsBinaryTransport);
            Assert.That(m_endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.None));
            Assert.That(m_endpoint.SecurityPolicyUri, Is.EqualTo(SecurityPolicies.None));
            Assert.That(m_endpoint.UserIdentityTokens.Contains(p => p.TokenType == UserTokenType.Anonymous), Is.True);

            m_client = new ClientFixture(m_telemetry);
            await m_client.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            m_client.Config.TransportQuotas!.MaxMessageSize = 4 * 1024 * 1024;
        }

        [OneTimeTearDown]
        public async Task StopAsync()
        {
            if (m_client != null)
            {
                await m_client.DisposeAsync().ConfigureAwait(false);
            }
            await m_host.StopAsync().ConfigureAwait(false);
            if (Directory.Exists(m_pkiRoot))
            {
                Directory.Delete(m_pkiRoot, recursive: true);
            }
        }

        [TestCase(Mode.Full)]
        [TestCase(Mode.Materialized)]
        [TestCase(Mode.Explicit)]
        [CancelAfter(60_000)]
        public Task ReadNestedMultipleVectors(Mode mode, CancellationToken ct)
        {
            // No sibling root can prime the cache with any of the three child types.
            return ReadTwiceAsync(mode, ct,
                new Sample(Nodes.Data_Static_Scalar_MultipleVectorsValue, ModelTypes.MultipleVectors,
                    Variant.FromStructure(Nested())));
        }

        [TestCase(Mode.Full)]
        [TestCase(Mode.Materialized)]
        [TestCase(Mode.Explicit)]
        [CancelAfter(60_000)]
        public Task ReadVectorFamilyBatch(Mode mode, CancellationToken ct)
        {
            ArrayOf<MultipleVectors> parents =
            [
                new()
                {
                    Vector = SecondVector(), VectorUnion = Union(0), VectorWithOptionalFields = Optional(0),
                    VectorArray = [], VectorUnionArray = [], VectorWithOptionalFieldsArray = []
                },
                new()
                {
                    Vector = FirstVector(), VectorUnion = Union(1), VectorWithOptionalFields = Optional(7),
                    VectorArray = [SecondVector()],
                    VectorUnionArray = [Union(0)],
                    VectorWithOptionalFieldsArray = [Optional(5)]
                },
                Nested()
            ];
            ArrayOf<TestData.Vector> vectors = [FirstVector(), SecondVector(), FirstVector()];
            ArrayOf<VectorUnion> unions = [Union(2), Union(0), Union(3), Union(1)];
            ArrayOf<VectorWithOptionalFields> optionals =
            [
                Optional(5), Optional(0), Optional(7), Optional(1), Optional(6), Optional(2), Optional(4), Optional(3)
            ];
            return ReadTwiceAsync(mode, ct,
                new(Nodes.Data_Static_Array_MultipleVectorsValue, ModelTypes.MultipleVectors,
                    Variant.FromStructure(parents)),
                new(Nodes.Data_Static_Scalar_VectorValue, ModelTypes.Vector, Variant.FromStructure(SecondVector())),
                new(Nodes.Data_Static_Array_VectorValue, ModelTypes.Vector, Variant.FromStructure(vectors)),
                new(Nodes.Data_Static_Scalar_VectorUnionValue, ModelTypes.VectorUnion, Variant.FromStructure(Union(3))),
                new(Nodes.Data_Static_Array_VectorUnionValue, ModelTypes.VectorUnion, Variant.FromStructure(unions)),
                new(Nodes.Data_Static_Scalar_VectorWithOptionalFieldsValue, ModelTypes.VectorWithOptionalFields,
                    Variant.FromStructure(Optional(7))),
                new(Nodes.Data_Static_Array_VectorWithOptionalFieldsValue, ModelTypes.VectorWithOptionalFields,
                    Variant.FromStructure(optionals)));
        }

        [TestCase(Mode.Full)]
        [TestCase(Mode.Materialized)]
        [TestCase(Mode.Explicit)]
        [CancelAfter(60_000)]
        public Task ReadHeterogeneousStructures(Mode mode, CancellationToken ct)
        {
            var solo = new ArrayValueDataType { Int32Value = [7], StringValue = ["solo"] };
            return ReadTwiceAsync(mode, ct,
                new(Nodes.Data_Static_Scalar_StructureValue, DataTypeIds.Structure, Variant.FromStructure(solo)),
                new(Nodes.Data_Static_Array_StructureValue, DataTypeIds.Structure, Heterogeneous("first")));
        }

        private static Variant Heterogeneous(string first)
        {
            // These types are not named by the enclosing Structure and BaseDataType fields.
            // Discovery has to follow the actual wire bodies, not just the parent's schema.
            ArrayOf<IEncodeable> cells = [FirstVector(), Union(2), Optional(5), SecondVector(), Optional(0), Union(3)];
            ArrayOf<IEncodeable> models =
            [
                new ScalarStructureDataType
                {
                    BooleanValue = true, ByteValue = 255, Int32Value = -1, StringValue = first,
                    GuidValue = new Uuid("fc9c0261-2a44-4225-8103-6512bb36c1a0"), VariantValue = Variant.From(123),
                    EnumerationValue = 2, StructureValue = new ExtensionObject(Nested())
                },
                new ArrayValueDataType { Int32Value = [3, -2, 3], StringValue = ["b", string.Empty, "a"] },
                new ScalarStructureDataType
                {
                    BooleanValue = false, ByteValue = 7, Int32Value = 0, StringValue = "last",
                    GuidValue = new Uuid("5b1261b5-16a7-4cdb-b12b-7b39d2a372fc"),
                    VariantValue = Variant.FromStructure(cells.ToMatrix([2, 3]))
                }
            ];
            return Variant.FromStructure(models);
        }

        [TestCase(Mode.Full)]
        [TestCase(Mode.Materialized)]
        [TestCase(Mode.Explicit)]
        [CancelAfter(60_000)]
        public Task ReadEnumerationAndEmptyArrays(Mode mode, CancellationToken ct)
        {
            ArrayOf<int> numbers = [1, 0, 2, 1];
            return ReadTwiceAsync(mode, ct,
                new(Nodes.Data_Static_Scalar_EnumerationValue, DataTypeIds.Enumeration, Variant.From(2)),
                new(Nodes.Data_Static_Array_EnumerationValue, DataTypeIds.Enumeration, Variant.From(numbers)),
                new(Nodes.Data_Static_Array_StructureValue, DataTypeIds.Structure,
                    Variant.From(ArrayOf<ExtensionObject>.Empty)),
                new(Nodes.Data_Static_Array_VectorValue, ModelTypes.Vector,
                    Variant.FromStructure(ArrayOf<TestData.Vector>.Empty)));
        }

        [TestCase(Mode.Full)]
        [TestCase(Mode.Materialized)]
        [TestCase(Mode.Explicit)]
        [CancelAfter(60_000)]
        public Task ReadReferenceFeaturesOptionSet(Mode mode, CancellationToken ct)
        {
            ReferenceFeaturesOptionSet features = Features(0x01);
            Assert.That(features.TypeId, Is.EqualTo(s_optionSetType));
            Assert.That(features.BinaryEncodingId, Is.EqualTo(
                new ExpandedNodeId("ReferenceFeaturesOptionSet_DefaultBinary", ReferenceNamespaces.ReferenceServer)));
            return ReadTwiceAsync(mode, ct, new Sample(s_features, s_optionSetType, Variant.FromStructure(features)));
        }

        private static ReferenceFeaturesOptionSet Features(byte high) => new()
        {
            Value = ByteString.From(0x05, high),
            ValidBits = ByteString.From(0xFF, 0x03)
        };

        private static TestData.Vector FirstVector() => new() { X = 1.25, Y = -2.5, Z = 8 };

        private static TestData.Vector SecondVector() => new() { X = -9, Y = 0, Z = 3.5 };

        private static VectorUnion Union(uint selector) => new()
        {
            SwitchField = (VectorUnionFields)selector,
            X = -4.5,
            Y = 0,
            Z = 9.75
        };

        private static VectorWithOptionalFields Optional(uint mask) => new()
        {
            EncodingMask = mask,
            X = -11.25,
            Y = 6.5,
            Z = 0
        };

        private static MultipleVectors Nested() => new()
        {
            Vector = FirstVector(),
            VectorUnion = Union(3),
            VectorWithOptionalFields = Optional(5),
            VectorArray = [SecondVector(), FirstVector()],
            VectorUnionArray = [Union(2), Union(0), Union(3), Union(1)],
            VectorWithOptionalFieldsArray = [Optional(7), Optional(0), Optional(5)]
        };

        private sealed record Sample(ExpandedNodeId Id, ExpandedNodeId DataType, Variant Expected);

        /// <summary>
        /// Mimic a pre-1.04 server while using its real BinarySchema dictionary and encodings.
        /// Resolving another type from the same dictionary must not download it again.
        /// </summary>
        [TestCaseSource(nameof(DictionaryCases))]
        [CancelAfter(60_000)]
        public async Task DictionaryDiscoveryStartsOnDemandAsync(
            Mode mode,
            StatusCode definitionStatus,
            int maxTypes,
            CancellationToken ct)
        {
            using var bridge = new BinaryBridge(m_host.Server, m_endpoint) { DefinitionStatus = definitionStatus };
            using HttpsTransportChannel channel = await OpenChannelAsync(bridge, ct).ConfigureAwait(false);
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                LazyComplexTypes = new LazyComplexTypeOptions
                {
                    MaxTypesPerLoad = maxTypes,
                    Delivery = mode == Mode.Materialized
                        ? ComplexTypeDelivery.Materialized
                        : ComplexTypeDelivery.Explicit
                }
            };
            await using ISession session = factory.Create(channel, m_client.Config,
                new ConfiguredEndpoint(null, m_endpoint, channel.EndpointConfiguration));
            await session.OpenAsync(mode.ToString(), 60_000, new UserIdentity(), default, false, ct)
                .ConfigureAwait(false);
            Assert.That(bridge.DictionaryBrowses, Is.Zero);
            NodeId node = ExpandedNodeId.ToNodeId(Nodes.Data_Static_Structure_VectorStructure, session.NamespaceUris);
            if (definitionStatus == StatusCodes.BadUserAccessDenied || maxTypes == 1)
            {
                StatusCode expected = maxTypes == 1 ? StatusCodes.BadEncodingLimitsExceeded : definitionStatus;
                await Assert.ThatAsync(
                    () => session.ReadValueAsync(node, ct),
                    Throws.TypeOf<ComplexTypeDeliveryException>()
                        .With.Property(nameof(ComplexTypeDeliveryException.StatusCode)).EqualTo(expected))
                    .ConfigureAwait(false);
                Assert.That(bridge.DictionaryBrowses, Is.EqualTo(maxTypes == 1 ? 1 : 0));
                AssertFactory(session, registered: false);
                return;
            }

            // The default scalar has a random Variant that may introduce an unrelated encoding.
            var saved = new List<(BaseVariableState Node, Variant Value, VariableValueSource Source)>();
            try
            {
                NodeId second = PrepareNodes(session.NamespaceUris,
                    [new Sample(Nodes.Data_Static_Scalar_StructureValue, DataTypeIds.Structure,
                        Variant.FromStructure(new ScalarStructureDataType { VariantValue = Variant.From(123) }))],
                    saved)[0].NodeId;
                bridge.ApplicationNodes = [node, second];
                int reads = bridge.Reads;
                await CheckAsync(node, ModelTypes.Vector, first: true).ConfigureAwait(false);
                int afterDiscovery = bridge.Browses;
                await CheckAsync(second, ModelTypes.ScalarStructureDataType, first: false).ConfigureAwait(false);
                Assert.That(bridge.Browses, Is.EqualTo(afterDiscovery));
                Assert.That(bridge.Reads, Is.EqualTo(reads + 2));
                AssertFactory(session, registered: false);
            }
            finally
            {
                RestoreNodes(saved);
            }

            async Task CheckAsync(NodeId id, ExpandedNodeId expected, bool first)
            {
                DataValue value = await session.ReadValueAsync(id, ct).ConfigureAwait(false);
                ExtensionObject body = value.WrappedValue.GetExtensionObject();
                if (mode == Mode.Explicit)
                {
                    Assert.That(bridge.DictionaryBrowses, Is.EqualTo(first ? 0 : 1));
                    Assert.That(body.TryGetAsBinary(out _), Is.True);
                    body = await body.ResolveAsync(ct).ConfigureAwait(false);
                }
                Assert.That(Decoded(body, mode.ToString()).TypeId, Is.EqualTo(expected));
                Assert.That(bridge.DictionaryBrowses, Is.EqualTo(1));
            }
        }

        private static IEnumerable<TestCaseData> DictionaryCases()
        {
            yield return new TestCaseData(Mode.Materialized, StatusCodes.BadAttributeIdInvalid, 256);
            yield return new TestCaseData(Mode.Explicit, StatusCodes.BadNotSupported, 256);
            yield return new TestCaseData(Mode.Materialized, StatusCodes.BadUserAccessDenied, 256);
            yield return new TestCaseData(Mode.Materialized, StatusCodes.BadAttributeIdInvalid, 1);
        }

        private async Task<HttpsTransportChannel> OpenChannelAsync(BinaryBridge bridge, CancellationToken ct)
        {
            ApplicationConfiguration config = m_client.Config;
            ServiceMessageContext context = config.CreateMessageContext();
            var settings = new TransportChannelSettings
            {
                Description = m_endpoint,
                Configuration = EndpointConfiguration.Create(config),
                Factory = context.Factory,
                NamespaceUris = context.NamespaceUris,
                ServerUris = context.ServerUris
            };
            var channel = new HttpsTransportChannel(Utils.UriSchemeHttps, m_telemetry, httpClientFactory: bridge);
            try
            {
                await channel.OpenAsync(new Uri(m_endpoint.EndpointUrl!), settings, ct).ConfigureAwait(false);
                Assert.That(bridge.Client, Is.Not.Null, "The channel must use the in-memory HTTP pipeline.");
                return channel;
            }
            catch
            {
                channel.Dispose();
                throw;
            }
        }

        [TestCase(ComplexTypeDelivery.Materialized)]
        [TestCase(ComplexTypeDelivery.Explicit)]
        [CancelAfter(60_000)]
        public async Task ApplicationCodecRegisteredAfterBootstrapTakesPrecedenceAsync(
            ComplexTypeDelivery delivery, CancellationToken ct)
        {
            using var bridge = new BinaryBridge(m_host.Server, m_endpoint);
            using HttpsTransportChannel channel = await OpenChannelAsync(bridge, ct).ConfigureAwait(false);
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                LazyComplexTypes = new LazyComplexTypeOptions { Delivery = delivery }
            };
            await using ISession session = factory.Create(channel, m_client.Config,
                new ConfiguredEndpoint(null, m_endpoint, channel.EndpointConfiguration));
            await session.OpenAsync(delivery.ToString(), 60_000, new UserIdentity(), default, false, ct)
                .ConfigureAwait(false);
            NodeId id = ExpandedNodeId.ToNodeId(Nodes.Data_Static_Structure_VectorStructure, session.NamespaceUris);
            DataValue first = await session.ReadValueAsync(id, ct).ConfigureAwait(false);
            ExtensionObject body = first.WrappedValue.GetExtensionObject();
            Assert.That(body.TryGetValue(out TestData.Vector? _), Is.False);
            session.Factory.Builder.AddEncodeableType<TestData.Vector>().Commit();
            Assert.That(session.Factory.ContainsEncodeableType(ModelTypes.Vector), Is.True);
            if (delivery == ComplexTypeDelivery.Explicit)
            {
                ExtensionObject typed = await body.ResolveAsync(ct).ConfigureAwait(false);
                Assert.That(typed.TryGetValue(out TestData.Vector? _), Is.True);
                Assert.That(body.TryGetAsBinary(out _), Is.True);
            }
            else
            {
                DataValue second = await session.ReadValueAsync(id, ct).ConfigureAwait(false);
                Assert.That(second.WrappedValue.TryGetStructure<TestData.Vector>(out TestData.Vector? _), Is.True);
            }
            Assert.That(session.Factory.ContainsEncodeableType(ModelTypes.ScalarStructureDataType), Is.False);
        }

        private async Task ReadTwiceAsync(Mode mode, CancellationToken ct, params Sample[] samples)
        {
            using var bridge = new BinaryBridge(m_host.Server, m_endpoint);
            using HttpsTransportChannel channel = await OpenChannelAsync(bridge, ct).ConfigureAwait(false);
            int loads = 0;
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                LazyComplexTypes = mode == Mode.Full ? null : new LazyComplexTypeOptions
                {
                    Delivery = mode == Mode.Explicit ? ComplexTypeDelivery.Explicit : ComplexTypeDelivery.Materialized,
                    TypeIdleTimeout = null,
                    TypeBuilderFactory = () =>
                    {
                        Interlocked.Increment(ref loads);
                        return new DefaultComplexTypeFactory();
                    }
                }
            };
            await using ISession session = factory.Create(channel, m_client.Config,
                new ConfiguredEndpoint(null, m_endpoint, channel.EndpointConfiguration));
            await session.OpenAsync(mode.ToString(), 60_000, new UserIdentity(), default, false, ct)
                .ConfigureAwait(false);
            var saved = new List<(BaseVariableState Node, Variant Value, VariableValueSource Source)>();
            try
            {
                Assert.That(bridge.SessionCreated, Is.True);
                AssertFactory(session, registered: false);
                if (mode == Mode.Full)
                {
                    using var system = ComplexTypeSystem.Create(session, m_telemetry);
                    Assert.That(await system.LoadAsync(onlyEnumTypes: false, throwOnError: true, ct: ct)
                        .ConfigureAwait(false), Is.True);
                }
                AssertFactory(session, mode == Mode.Full);
                Assert.That(loads, Is.Zero);

                ArrayOf<ReadValueId> items = PrepareNodes(session.NamespaceUris, samples, saved);
                bool discover = mode != Mode.Full && samples.Any(s => !Bodies(s.Expected).IsEmpty);
                await ReadAsync(cold: true).ConfigureAwait(false);
                await ReadAsync(cold: false).ConfigureAwait(false);
                if (mode != Mode.Full)
                {
                    Assert.That(bridge.DictionaryBrowses, Is.Zero);
                }

                async Task ReadAsync(bool cold)
                {
                    string pass = $"{mode} {(cold ? "cold" : "warm")}";
                    int before = loads;
                    int reads = bridge.Reads;
                    int browses = bridge.Browses;
                    ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Both, items, ct)
                        .ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True, pass);
                    Assert.That(response.Results.Count, Is.EqualTo(samples.Length), pass);
                    AssertDiscovery(cold && discover && mode == Mode.Materialized);
                    await CheckResponseAsync(session.MessageContext, mode, samples, response, cold, pass, ct)
                        .ConfigureAwait(false);
                    AssertDiscovery(cold && discover);

                    void AssertDiscovery(bool expected)
                    {
                        // Resolving the retained copies must not re-read the application values.
                        Assert.That(bridge.Reads, Is.EqualTo(reads + 1), pass);
                        AssertFactory(session, mode == Mode.Full);
                        Assert.That(loads, expected ? Is.Positive : Is.EqualTo(before), pass);
                        Assert.That(bridge.Browses, expected ? Is.GreaterThan(browses) : Is.EqualTo(browses), pass);
                    }
                }
            }
            finally
            {
                RestoreNodes(saved);
                await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        private static void RestoreNodes(
            List<(BaseVariableState Node, Variant Value, VariableValueSource Source)> saved)
        {
            foreach ((BaseVariableState node, Variant value, VariableValueSource source) in saved)
            {
                node.Value = value;
                node.ValueSource = source;
            }
        }

        private ArrayOf<ReadValueId> PrepareNodes(NamespaceTable namespaces, Sample[] samples,
            List<(BaseVariableState Node, Variant Value, VariableValueSource Source)> saved)
        {
            var manager = m_host.Server.CurrentInstance.NodeManager.AsyncNodeManagers
                .OfType<TestDataNodeManager>().Single();
            NamespaceTable uris = m_host.Server.MessageContext.NamespaceUris;
            var items = new ReadValueId[samples.Length];
            for (int i = 0; i < samples.Length; i++)
            {
                Sample sample = samples[i];
                var id = ExpandedNodeId.ToNodeId(sample.Id, namespaces);
                Assert.That(id.IsNull, Is.False, $"{sample.Id}");
                items[i] = new ReadValueId { NodeId = id, AttributeId = Attributes.Value };
                if (sample.Id == s_features)
                {
                    continue; // The reference model already supplies a fixed value.
                }
                var node = manager.FindPredefinedNode<BaseVariableState>(ExpandedNodeId.ToNodeId(sample.Id, uris));
                Assert.That(node, Is.Not.Null, $"{sample.Id}");
                Assert.That(node.NodeId, Is.EqualTo(id));
                Assert.That(node.DataType, Is.EqualTo(ExpandedNodeId.ToNodeId(sample.DataType, uris)));
                Assert.That(node.ValueRank, Is.EqualTo(sample.Expected.TypeInfo.ValueRank));
                saved.Add((node, node.Value, node.ValueSource));
                // The scalar Vector normally delegates to a generated VectorVariableValue.
                node.ValueSource = VariableValueSource.Stored;
                node.Value = sample.Expected.Copy();
            }
            return items.ToArrayOf();
        }

        private async Task CheckResponseAsync(IServiceMessageContext client, Mode mode, Sample[] samples,
            ReadResponse response, bool cold, string pass, CancellationToken ct)
        {
            // Inspect every envelope before resolving any of them. Re-read the originals after edits.
            var retained = new Queue<(ExpandedNodeId Id, ByteString Bytes)>();
            for (int i = 0; i < samples.Length; i++)
            {
                DataValue result = response.Results[i];
                string path = $"{pass} {samples[i].Id}";
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, $"{path}: {result.StatusCode}");
                Assert.That(result.WrappedValue.TypeInfo, Is.EqualTo(samples[i].Expected.TypeInfo), path);
                if (mode == Mode.Explicit)
                {
                    foreach (ExtensionObject body in Bodies(result.WrappedValue))
                    {
                        retained.Enqueue((body.TypeId, AssertOpaque(body, client, path).Copy()));
                    }
                }
            }
            for (int i = 0; i < samples.Length; i++)
            {
                Variant value = response.Results[i].WrappedValue;
                if (mode == Mode.Explicit && value.TypeInfo.BuiltInType == BuiltInType.ExtensionObject)
                {
                    ArrayOf<ExtensionObject> bodies = Bodies(value);
                    var resolved = new ExtensionObject[bodies.Count];
                    for (int j = 0; j < bodies.Count; j++)
                    {
                        resolved[j] = await bodies[j].ResolveAsync(ct).ConfigureAwait(false);
                        Assert.That(resolved[j].TypeId, Is.EqualTo(bodies[j].TypeId), $"{pass} {samples[i].Id}[{j}]");
                    }
                    value = value.TypeInfo.IsScalar ? Variant.From(resolved[0]) : Variant.From(resolved.ToArrayOf());
                }
                CheckSample(client, mode, samples[i], value, cold, $"{pass} {samples[i].Id}");
            }
            if (mode == Mode.Explicit)
            {
                foreach (DataValue result in response.Results)
                {
                    foreach (ExtensionObject body in Bodies(result.WrappedValue))
                    {
                        (ExpandedNodeId id, ByteString bytes) = retained.Dequeue();
                        Assert.That(body.TypeId, Is.EqualTo(id), pass);
                        Assert.That(AssertOpaque(body, client, pass), Is.EqualTo(bytes), pass);
                    }
                }
                Assert.That(retained, Is.Empty, pass);
            }
        }

        private static void AssertFactory(ISession session, bool registered)
        {
            // Includes dependencies and types unrelated to the batch.
            foreach (ExpandedNodeId id in new[] { ModelTypes.MultipleVectors, ModelTypes.Vector,
                ModelTypes.VectorUnion, ModelTypes.VectorWithOptionalFields, ModelTypes.ScalarStructureDataType,
                ModelTypes.ArrayValueDataType, s_optionSetType })
            {
                Assert.That(session.Factory.ContainsEncodeableType(id), Is.EqualTo(registered), $"{id}");
            }
        }

        private static ArrayOf<ExtensionObject> Bodies(Variant value)
        {
            if (value.TypeInfo.BuiltInType == BuiltInType.Int32)
            {
                return [];
            }
            if (value.TryGetValue(out ExtensionObject scalar))
            {
                return [scalar];
            }
            Assert.That(value.TryGetValue(out ArrayOf<ExtensionObject> array), Is.True);
            Assert.That(array.IsNull, Is.False);
            return array;
        }

        private static ByteString AssertOpaque(ExtensionObject body, IServiceMessageContext context, string path)
        {
            Assert.That(body.TryGetAsBinary(out ByteString bytes), Is.True, path);
            Assert.That(bytes.IsEmpty, Is.False, path);
            Assert.That(body.TryGetValue(out IEncodeable? _, context), Is.False, path);
            return bytes;
        }

        private void CheckSample(IServiceMessageContext client, Mode mode, Sample sample, Variant actual,
            bool cold, string path)
        {
            Check(sample.Expected);
            if (!cold)
            {
                return;
            }
            if (sample.Id == Nodes.Data_Static_Scalar_MultipleVectorsValue)
            {
                var parent = (IStructure)Decoded(actual.GetExtensionObject(), path);
                var child = (IStructure)Decoded(parent["Vector"].GetExtensionObject(), path);
                child["X"] = Variant.From(42.5);
                MultipleVectors edited = Nested();
                edited.Vector.X = 42.5;
                Check(Variant.FromStructure(edited));
            }
            else if (sample.Id == Nodes.Data_Static_Scalar_VectorUnionValue)
            {
                var fields = (IStructure)Decoded(actual.GetExtensionObject(), path);
                fields["Y"] = Variant.From(12.5);
                VectorUnion edited = Union(2);
                edited.Y = 12.5;
                Check(Variant.FromStructure(edited));
                fields["Y"] = Variant.Null;
                Check(Variant.FromStructure(Union(0)));
            }
            else if (sample.Id == Nodes.Data_Static_Scalar_VectorWithOptionalFieldsValue)
            {
                var fields = (IStructure)Decoded(actual.GetExtensionObject(), path);
                fields["Y"] = Variant.Null;
                fields["X"] = Variant.From(17.0);
                VectorWithOptionalFields edited = Optional(5);
                edited.X = 17;
                Check(Variant.FromStructure(edited));
            }
            else if (sample.Id == Nodes.Data_Static_Array_StructureValue && !Bodies(actual).IsEmpty)
            {
                var first = (IStructure)Decoded(Bodies(actual)[0], path);
                first["StringValue"] = Variant.From("edited");
                Check(Heterogeneous("edited"));
            }
            else if (sample.Id == s_features)
            {
                var bits = (Encoders.OptionSet)Decoded(actual.GetExtensionObject(), path);
                bits["Redundancy"] = true;
                Check(Variant.FromStructure(Features(0x03)));
            }

            void Check(Variant expected)
            {
                // Observe delivery before giving the encoder a chance to touch any body.
                ArrayOf<ExtensionObject> models = Bodies(expected);
                ArrayOf<ExtensionObject> received = Bodies(actual);
                Assert.That(received.Count, Is.EqualTo(models.Count), path);
                for (int i = 0; i < models.Count; i++)
                {
                    string element = $"{path}[{i}]";
                    IEncodeable model = Decoded(models[i], element);
                    Assert.That(client.Factory.ContainsEncodeableType(model.BinaryEncodingId),
                        Is.EqualTo(mode == Mode.Full), element);
                    Assert.That(received[i].TypeId, Is.EqualTo(model.BinaryEncodingId), element);
                    AssertFields(Decoded(received[i], element), model, element);
                }

                // Encoding the whole Variant preserves the scalar/array distinction, including empty arrays.
                using var encoder = new BinaryEncoder(client);
                encoder.WriteVariant(null, actual);
                byte[] buffer = encoder.CloseAndReturnBuffer()!;
                using var local = new BinaryDecoder(buffer, client);
                using var server = new BinaryDecoder(buffer, m_host.Server.MessageContext);
                Variant localValue = local.ReadVariant(null);
                Variant serverValue = server.ReadVariant(null);
                Assert.That(localValue.TypeInfo, Is.EqualTo(expected.TypeInfo), path);
                Assert.That(serverValue.TypeInfo, Is.EqualTo(expected.TypeInfo), path);
                if (expected.TypeInfo.BuiltInType == BuiltInType.Int32)
                {
                    Assert.That(actual, Is.EqualTo(expected), path);
                    Assert.That(localValue, Is.EqualTo(expected), path);
                    Assert.That(serverValue, Is.EqualTo(expected), path);
                    return;
                }
                ArrayOf<ExtensionObject> copies = Bodies(localValue);
                ArrayOf<ExtensionObject> concrete = Bodies(serverValue);
                Assert.That(copies.Count, Is.EqualTo(models.Count), path);
                Assert.That(concrete.Count, Is.EqualTo(models.Count), path);
                for (int i = 0; i < models.Count; i++)
                {
                    string element = $"{path}[{i}]";
                    IEncodeable model = Decoded(models[i], element);
                    Assert.That(copies[i].TypeId, Is.EqualTo(model.BinaryEncodingId), element);
                    Assert.That(concrete[i].TypeId, Is.EqualTo(model.BinaryEncodingId), element);
                    if (mode == Mode.Full)
                    {
                        AssertFields(Decoded(copies[i], element), model, element);
                    }
                    else
                    {
                        AssertOpaque(copies[i], client, element);
                    }
                    IEncodeable decoded = Decoded(concrete[i], element);
                    if (model is ReferenceFeaturesOptionSet)
                    {
                        // The reference server registers a runtime OptionSet from its address space.
                        // Also read the same bytes with the generated model, independent of that builder.
                        AssertFields(decoded, model, element);
                        ServiceMessageContext oracle = m_host.Config.CreateMessageContext();
                        oracle.NamespaceUris = m_host.Server.MessageContext.NamespaceUris;
                        oracle.Factory.Builder.AddEncodeableType(typeof(ReferenceFeaturesOptionSet)).Commit();
                        using var reader = new BinaryDecoder(buffer, oracle);
                        decoded = Decoded(reader.ReadVariant(null).GetExtensionObject(), element);
                    }
                    Assert.That(decoded, Is.TypeOf(model.GetType()), element);
                    // Generated equality compares every field (including defaults), mask and active arm.
                    Assert.That(model.IsEqual(decoded), Is.True, $"{element}: {decoded}");
                }
            }
        }

        private static IEncodeable Decoded(ExtensionObject body, string path)
        {
            Assert.That(body.TryGetValue(out IEncodeable? decoded), Is.True, path);
            return decoded!;
        }

        private static void AssertFields(IEncodeable actual, IEncodeable expected, string path)
        {
            Assert.That(actual.TypeId, Is.EqualTo(expected.TypeId), path);
            Assert.That(actual.BinaryEncodingId, Is.EqualTo(expected.BinaryEncodingId), path);
            if (expected is ReferenceFeaturesOptionSet features)
            {
                var bits = (Encoders.OptionSet)actual;
                Assert.That(bits.Value, Is.EqualTo(features.Value), path);
                Assert.That(bits.ValidBits, Is.EqualTo(features.ValidBits), path);
                Assert.That(bits.Definition.IsOptionSet, Is.True, path);
                Assert.That(bits.Definition.Fields.Count, Is.EqualTo(s_featureNames.Length), path);
                for (int i = 0; i < s_featureNames.Length; i++)
                {
                    Assert.That(bits.Definition.Fields[i].Name, Is.EqualTo(s_featureNames[i]), path);
                    Assert.That(bits.Definition.Fields[i].Value, Is.EqualTo(i), path);
                }
                bool edited = features.Value.Span[1] == 0x03;
                Assert.That(bits.GetSetFieldNames(), Is.EqualTo(edited ? s_editedFeatures : s_setFeatures), path);
                Assert.That(bits["Redundancy"], Is.EqualTo(edited), path);
                Assert.That(bits.ValidBits.Span[1] & 0x02, Is.Not.Zero, "Bit 9 is valid even when clear.");
                Assert.That(bits.ValidBits.Span[1] & 0x04, Is.Zero, "Bit 10 is not defined.");
                return;
            }
            var fields = (IStructure)actual;
            switch (expected)
            {
                case MultipleVectors parent:
                    Assert.That(fields.GetFields().Select(f => f.Name), Is.EqualTo(s_nestedFields), path);
                    Child("Vector", parent.Vector);
                    Child("VectorUnion", parent.VectorUnion);
                    Child("VectorWithOptionalFields", parent.VectorWithOptionalFields);
                    Children("VectorArray", parent.VectorArray);
                    Children("VectorUnionArray", parent.VectorUnionArray);
                    Children("VectorWithOptionalFieldsArray", parent.VectorWithOptionalFieldsArray);
                    break;
                case TestData.Vector v:
                    Coordinates(v.X, v.Y, v.Z);
                    break;
                case VectorUnion union:
                    uint selector = (uint)union.SwitchField;
                    Assert.That(((Encoders.Union)actual).SwitchField, Is.EqualTo(selector), path);
                    Coordinates(selector == 1 ? union.X : null, selector == 2 ? union.Y : null,
                        selector == 3 ? union.Z : null);
                    break;
                case VectorWithOptionalFields optional:
                    uint mask = optional.EncodingMask;
                    Assert.That(((Encoders.StructureWithOptionalFields)actual).EncodingMask, Is.EqualTo(mask), path);
                    Coordinates((mask & 1) != 0 ? optional.X : null, (mask & 2) != 0 ? optional.Y : null,
                        (mask & 4) != 0 ? optional.Z : null);
                    break;
                case ScalarStructureDataType scalar:
                    Assert.That(fields.GetFields(), Has.Count.EqualTo(27), path);
                    Assert.That(fields.GetFields().All(f => f.TypeInfo.IsScalar), Is.True, path);
                    Assert.That(fields["BooleanValue"], Is.EqualTo(Variant.From(scalar.BooleanValue)), path);
                    Assert.That(fields["ByteValue"], Is.EqualTo(Variant.From(scalar.ByteValue)), path);
                    Assert.That(fields["Int32Value"], Is.EqualTo(Variant.From(scalar.Int32Value)), path);
                    Assert.That(fields["StringValue"], Is.EqualTo(Variant.From(scalar.StringValue!)), path);
                    Assert.That(fields["GuidValue"], Is.EqualTo(Variant.From(scalar.GuidValue)), path);
                    Assert.That(fields["EnumerationValue"].TryGetValue(out int enumeration), Is.True, path);
                    Assert.That(enumeration, Is.EqualTo(scalar.EnumerationValue), path);
                    if (!scalar.StructureValue.IsNull)
                    {
                        Child("StructureValue", Decoded(scalar.StructureValue, path));
                    }
                    if (scalar.VariantValue.TypeInfo.IsMatrix)
                    {
                        Assert.That(fields["VariantValue"].TryGetStructure(out MatrixOf<IEncodeable> cells),
                            Is.True, path);
                        Assert.That(cells.Dimensions, Is.EqualTo(s_matrixDimensions), path);
                        ArrayOf<IEncodeable> values = cells.ToArrayOf();
                        ArrayOf<IEncodeable> models = scalar.VariantValue.GetStructureMatrix<IEncodeable>().ToArrayOf();
                        Assert.That(values.Count, Is.EqualTo(6), path);
                        for (int i = 0; i < models.Count; i++)
                        {
                            AssertFields(values[i], models[i], $"{path}.VariantValue[{i}]");
                        }
                    }
                    else
                    {
                        Assert.That(fields["VariantValue"], Is.EqualTo(scalar.VariantValue), path);
                    }
                    break;
                case ArrayValueDataType array:
                    Assert.That(fields.GetFields(), Has.Count.EqualTo(27), path);
                    Assert.That(fields.GetFields().All(f => f.TypeInfo.IsArray), Is.True, path);
                    Assert.That(fields["Int32Value"], Is.EqualTo(Variant.From(array.Int32Value)), path);
                    Assert.That(fields["StringValue"], Is.EqualTo(Variant.From(array.StringValue)), path);
                    break;
                default:
                    Assert.Fail($"Unexpected model at {path}: {expected.TypeId}");
                    break;
            }

            void Coordinates(params double?[] values)
            {
                Assert.That(fields.GetFields().Select(f => f.Name), Is.EqualTo(s_coordinates), path);
                for (int i = 0; i < s_coordinates.Length; i++)
                {
                    string name = s_coordinates[i];
                    Variant field = fields[name];
                    if (values[i] is double expectedValue)
                    {
                        Assert.That(field.TryGetValue(out double number), Is.True, $"{path}.{name}");
                        Assert.That(number, Is.EqualTo(expectedValue), $"{path}.{name}");
                    }
                    else
                    {
                        Assert.That(field.IsNull, Is.True, $"{path}.{name}");
                    }
                }
            }

            void Child(string name, IEncodeable model)
            {
                string field = $"{path}.{name}";
                AssertFields(Decoded(fields[name].GetExtensionObject(), field), model, field);
            }

            void Children<T>(string name, ArrayOf<T> models) where T : IEncodeable
            {
                string field = $"{path}.{name}";
                Assert.That(fields[name].TryGetStructure(out ArrayOf<IEncodeable> children), Is.True, field);
                Assert.That(children.IsNull, Is.False, field);
                Assert.That(children.Count, Is.EqualTo(models.Count), field);
                for (int i = 0; i < models.Count; i++)
                {
                    AssertFields(children[i], models[i], $"{field}[{i}]");
                }
            }
        }

        private readonly string m_pkiRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        private ServerFixture<InMemoryServer> m_host = null!;
        private ClientFixture m_client = null!;
        private ITelemetryContext m_telemetry = null!;
        private EndpointDescription m_endpoint = null!;
        private static readonly ExpandedNodeId s_features =
            new("DataAccess_OptionSet_Features", ReferenceNamespaces.ReferenceServer);
        private static readonly ExpandedNodeId s_optionSetType =
            new("ReferenceFeaturesOptionSet", ReferenceNamespaces.ReferenceServer);
        private static readonly string[] s_featureNames =
        [
            "Reading", "Writing", "Subscribing", "Browsing", "Calling",
            "History", "Events", "Alarms", "Diagnostics", "Redundancy"
        ];
        private static readonly string[] s_setFeatures = ["Reading", "Subscribing", "Diagnostics"];
        private static readonly string[] s_editedFeatures = [.. s_setFeatures, "Redundancy"];
        private static readonly int[] s_matrixDimensions = [2, 3];
        private static readonly string[] s_coordinates = ["X", "Y", "Z"];
        private static readonly string[] s_nestedFields =
        [
            "Vector", "VectorUnion", "VectorWithOptionalFields",
            "VectorArray", "VectorUnionArray", "VectorWithOptionalFieldsArray"
        ];

        private sealed class InMemoryServer : ReferenceServer
        {
            public InMemoryServer(ITelemetryContext telemetry)
                : base(telemetry)
            {
            }

            public EndpointBase Endpoint { get; private set; } = null!;

            public override ValueTask CreateServiceHostEndpointAsync(
                Uri endpointUri, List<EndpointDescription> endpoints, EndpointConfiguration endpointConfiguration,
                ITransportListener listener, ICertificateValidatorEx certificateValidator,
                CancellationToken ct = default)
            {
                // Keep the real service dispatcher but never open the transport listener.
                Endpoint = GetEndpointInstance(this);
                return listener.DisposeAsync();
            }
        }

        private sealed class BinaryBridge : HttpMessageHandler, IOpcUaHttpClientFactory
        {
            public BinaryBridge(InMemoryServer server, EndpointDescription endpoint)
            {
                m_server = server;
                m_channel = new SecureChannelContext(Guid.NewGuid().ToString(), endpoint, RequestEncoding.Binary);
            }

            public StatusCode DefinitionStatus { get; init; }
            public ArrayOf<NodeId> ApplicationNodes { get; set; }
            public int DictionaryBrowses => Volatile.Read(ref m_dictionaryBrowses);
            public int Reads => Volatile.Read(ref m_reads);
            public int Browses => Volatile.Read(ref m_browses);
            public bool SessionCreated { get; private set; }
            public HttpClient? Client { get; private set; }

            public HttpClient CreateClient(string name) => Client ??= new HttpClient(this, disposeHandler: false);

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
#if NET8_0_OR_GREATER
                using Stream stream = await request.Content!.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
                using Stream stream = await request.Content!.ReadAsStreamAsync().ConfigureAwait(false);
#endif
                IServiceRequest service = BinaryDecoder.DecodeMessage<IServiceRequest>(stream, m_server.MessageContext);
                if (service is CreateSessionRequest)
                {
                    SessionCreated = true;
                }
                if (service is ReadRequest { TimestampsToReturn: TimestampsToReturn.Both } values &&
                    (ApplicationNodes.IsEmpty || values.NodesToRead.Contains(
                        item => item.AttributeId == Attributes.Value && ApplicationNodes.Contains(item.NodeId))))
                {
                    Interlocked.Increment(ref m_reads);
                }
                if (service is BrowseRequest or BrowseNextRequest)
                {
                    Interlocked.Increment(ref m_browses);
                }
                if (service is BrowseRequest browse &&
                    browse.NodesToBrowse.Contains(item => item.NodeId == ObjectIds.OPCBinarySchema_TypeSystem))
                {
                    Interlocked.Increment(ref m_dictionaryBrowses);
                }
                IServiceResponse response = await m_server.Endpoint
                    .ProcessRequestAsync(m_channel, service, cancellationToken).ConfigureAwait(false);
                if (DefinitionStatus != StatusCodes.Good && service is ReadRequest read &&
                    response is ReadResponse results)
                {
                    for (int i = 0; i < read.NodesToRead.Count; i++)
                    {
                        if (read.NodesToRead[i].AttributeId == Attributes.DataTypeDefinition)
                        {
                            results.Results = results.Results.ReplaceItem(
                                DataValue.FromStatusCode(DefinitionStatus), i);
                        }
                    }
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(BinaryEncoder.EncodeMessage(response, m_server.MessageContext))
                };
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Client?.Dispose();
                }
                base.Dispose(disposing);
            }

            private readonly InMemoryServer m_server;
            private readonly SecureChannelContext m_channel;
            private int m_reads;
            private int m_browses;
            private int m_dictionaryBrowses;
        }
    }
}
