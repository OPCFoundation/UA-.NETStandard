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
        /// <summary>
        /// Starts the in-memory reference server and configures the client for its anonymous binary endpoint.
        /// </summary>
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

        /// <summary>
        /// Disposes the client, stops the reference server and removes the fixture certificate stores.
        /// </summary>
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

        /// <summary>
        /// Reading a parent alone resolves all nested vector types without a separate read to prime the cache.
        /// </summary>
        [TestCase(ComplexTypeMode.Full)]
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        [CancelAfter(60_000)]
        public Task ReadNestedMultipleVectors(ComplexTypeMode mode, CancellationToken ct)
        {
            // No sibling root can prime the cache with any of the three child types.
            return ReadTwiceAsync(mode, ct,
                new Sample(Nodes.Data_Static_Scalar_MultipleVectorsValue, ModelTypes.MultipleVectors,
                    Variant.FromStructure(Nested())));
        }

        /// <summary>
        /// Batched scalar and array reads preserve vector coordinates, union selectors and optional field masks.
        /// </summary>
        [TestCase(ComplexTypeMode.Full)]
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        [CancelAfter(60_000)]
        public Task ReadVectorFamilyBatch(ComplexTypeMode mode, CancellationToken ct)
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

        /// <summary>
        /// Fields declared as Structure or BaseDataType resolve the concrete types carried by their wire bodies.
        /// </summary>
        [TestCase(ComplexTypeMode.Full)]
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        [CancelAfter(60_000)]
        public Task ReadHeterogeneousStructures(ComplexTypeMode mode, CancellationToken ct)
        {
            var solo = new ArrayValueDataType { Int32Value = [7], StringValue = ["solo"] };
            return ReadTwiceAsync(mode, ct,
                new(Nodes.Data_Static_Scalar_StructureValue, DataTypeIds.Structure, Variant.FromStructure(solo)),
                new(Nodes.Data_Static_Array_StructureValue, DataTypeIds.Structure, Heterogeneous("first")));
        }

        /// <summary>
        /// Enumeration values and empty structure arrays retain their types and ranks after a binary round trip.
        /// </summary>
        [TestCase(ComplexTypeMode.Full)]
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        [CancelAfter(60_000)]
        public Task ReadEnumerationAndEmptyArrays(ComplexTypeMode mode, CancellationToken ct)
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

        /// <summary>
        /// The server's feature bits decode by name and a change to the redundancy bit survives re-encoding.
        /// </summary>
        [TestCase(ComplexTypeMode.Full)]
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        [CancelAfter(60_000)]
        public Task ReadReferenceFeaturesOptionSet(ComplexTypeMode mode, CancellationToken ct)
        {
            ReferenceFeaturesOptionSet features = Features(0x01);
            Assert.That(features.TypeId, Is.EqualTo(s_optionSetType));
            Assert.That(features.BinaryEncodingId, Is.EqualTo(
                new ExpandedNodeId("ReferenceFeaturesOptionSet_DefaultBinary", ReferenceNamespaces.ReferenceServer)));
            return ReadTwiceAsync(mode, ct, new Sample(s_features, s_optionSetType, Variant.FromStructure(features)));
        }

        /// <summary>
        /// Mimic a pre-1.04 server while using its real BinarySchema dictionary and encodings.
        /// Resolving another type from the same dictionary must not download it again.
        /// </summary>
        [TestCaseSource(nameof(DictionaryCases))]
        [CancelAfter(60_000)]
        public async Task DictionaryDiscoveryStartsOnDemandAsync(
            ComplexTypeMode mode,
            StatusCode definitionStatus,
            int maxTypes,
            CancellationToken ct)
        {
            using var bridge = new BinaryBridge(m_host.Server, m_endpoint) { DefinitionStatus = definitionStatus };
            using HttpsTransportChannel channel = await OpenChannelAsync(bridge, ct).ConfigureAwait(false);
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                ComplexTypes = new ClientComplexTypeOptions
                {
                    MaxTypesPerLoad = maxTypes,
                    Mode = mode
                }
            };
            await using ISession session = factory.Create(channel, m_client.Config,
                new ConfiguredEndpoint(null, m_endpoint, channel.EndpointConfiguration));
            await session.OpenAsync(mode.ToString(), 60_000, new UserIdentity(), default, false, ct)
                .ConfigureAwait(false);
            Assert.That(bridge.DictionaryBrowses, Is.Zero);
            var node = ExpandedNodeId.ToNodeId(Nodes.Data_Static_Structure_VectorStructure, session.NamespaceUris);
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
                if (mode == ComplexTypeMode.Explicit)
                {
                    Assert.That(bridge.DictionaryBrowses, Is.EqualTo(first ? 0 : 1));
                    Assert.That(body.TryGetAsBinary(out _), Is.True);
                    body = await body.ResolveAsync(ct).ConfigureAwait(false);
                }
                Assert.That(Decoded(body, mode.ToString()).TypeId, Is.EqualTo(expected));
                Assert.That(bridge.DictionaryBrowses, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// Neither a registered codec nor a warm discovered codec should require another metadata request.
        /// </summary>
        [TestCase(ComplexTypeMode.OnDemand, true)]
        [TestCase(ComplexTypeMode.OnDemand, false)]
        [TestCase(ComplexTypeMode.Explicit, true)]
        [TestCase(ComplexTypeMode.Explicit, false)]
        [CancelAfter(60_000)]
        public async Task RepeatedVectorReadsReuseTheCodecAsync(
            ComplexTypeMode delivery, bool registered, CancellationToken ct)
        {
            using var bridge = new BinaryBridge(m_host.Server, m_endpoint);
            using HttpsTransportChannel channel = await OpenChannelAsync(bridge, ct).ConfigureAwait(false);
            int builds = 0;
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                ComplexTypes = new ClientComplexTypeOptions
                {
                    Mode = delivery,
                    TypeBuilderFactory = () =>
                    {
                        Interlocked.Increment(ref builds);
                        return new DefaultComplexTypeFactory();
                    }
                }
            };
            await using ISession session = factory.Create(channel, m_client.Config,
                new ConfiguredEndpoint(null, m_endpoint, channel.EndpointConfiguration));
            if (registered)
            {
                session.Factory.Builder.AddEncodeableType<TestData.Vector>().Commit();
            }
            await session.OpenAsync(delivery.ToString(), 60_000, new UserIdentity(), default, false, ct)
                .ConfigureAwait(false);
            var id = ExpandedNodeId.ToNodeId(Nodes.Data_Static_Structure_VectorStructure, session.NamespaceUris);
            bridge.ApplicationNodes = [id];
            Assert.That(builds, Is.Zero);
            IEncodeable? previous = null;
            for (int pass = 0; pass < 2; pass++)
            {
                int reads = bridge.Reads;
                int metadataReads = bridge.MetadataReads;
                int browses = bridge.Browses;
                int before = builds;
                DataValue value = await session.ReadValueAsync(id, ct).ConfigureAwait(false);
                ExtensionObject body = value.WrappedValue.GetExtensionObject();
                if (delivery == ComplexTypeMode.Explicit)
                {
                    Assert.That(body.TryGetAsBinary(out _), Is.True);
                    Assert.That(bridge.MetadataReads, Is.EqualTo(metadataReads));
                    Assert.That(bridge.Browses, Is.EqualTo(browses));
                    body = await body.ResolveAsync(ct).ConfigureAwait(false);
                }
                IEncodeable decoded = Decoded(body, delivery.ToString());
                Assert.That(bridge.Reads, Is.EqualTo(reads + 1));
                Assert.That(decoded.TypeId, Is.EqualTo(ModelTypes.Vector));
                if (registered)
                {
                    Assert.That(decoded, Is.InstanceOf<TestData.Vector>());
                }
                Assert.That(decoded, Is.Not.SameAs(previous));
                previous = decoded;
                if (registered || pass != 0)
                {
                    Assert.That(bridge.MetadataReads, Is.EqualTo(metadataReads));
                    Assert.That(bridge.Browses, Is.EqualTo(browses));
                    Assert.That(builds, Is.EqualTo(before));
                }
                else
                {
                    Assert.That(bridge.MetadataReads, Is.GreaterThan(metadataReads));
                    Assert.That(bridge.Browses, Is.GreaterThan(browses));
                    Assert.That(builds, Is.GreaterThan(before));
                }
            }
        }

        /// <summary>
        /// A metadata change during the first discovery restarts conversion, not the application read.
        /// </summary>
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        [CancelAfter(60_000)]
        public async Task ResetDuringDiscoveryKeepsTheOriginalReadAsync(ComplexTypeMode mode, CancellationToken ct)
        {
            using var bridge = new BinaryBridge(m_host.Server, m_endpoint);
            using HttpsTransportChannel channel = await OpenChannelAsync(bridge, ct).ConfigureAwait(false);
            await using var session = new Session(new ClientComplexTypeOptions { Mode = mode },
                channel, m_client.Config, new ConfiguredEndpoint(null, m_endpoint, channel.EndpointConfiguration));
            await session.OpenAsync(mode.ToString(), 60_000, new UserIdentity(), default, false, ct)
                .ConfigureAwait(false);
            var id = ExpandedNodeId.ToNodeId(Nodes.Data_Static_Structure_VectorStructure, session.NamespaceUris);
            bridge.ApplicationNodes = [id];
            int metadataAttempts = 0;
            bridge.BeforeDispatch = request =>
            {
                if (request is BrowseRequest && Interlocked.Increment(ref metadataAttempts) == 1)
                {
                    session.InvalidateTypeMetadata();
                }
            };
            int before = bridge.Reads;
            DataValue value = await session.ReadValueAsync(id, ct).ConfigureAwait(false);
            ExtensionObject body = value.WrappedValue.GetExtensionObject();
            if (mode == ComplexTypeMode.Explicit)
            {
                body = await body.ResolveAsync(ct).ConfigureAwait(false);
            }
            Assert.That(Decoded(body, mode.ToString()).TypeId, Is.EqualTo(ModelTypes.Vector));
            Assert.That(metadataAttempts, Is.GreaterThan(1));
            Assert.That(bridge.Reads, Is.EqualTo(before + 1));
        }

        /// <summary>
        /// An unrelated model change retries the received message locally. A channel loss instead
        /// leaves the sequence available for recovery before the reconnect callback has run.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(60_000)]
        public async Task NotificationDiscoveryKeepsTheSequenceAsync(bool drop, CancellationToken ct)
        {
            using var bridge = new BinaryBridge(m_host.Server, m_endpoint);
            using HttpsTransportChannel channel = await OpenChannelAsync(bridge, ct).ConfigureAwait(false);
            await using var session = new Session(new ClientComplexTypeOptions { Mode = ComplexTypeMode.OnDemand },
                channel, m_client.Config, new ConfiguredEndpoint(null, m_endpoint, channel.EndpointConfiguration));
            await session.OpenAsync("Notification", 60_000, new UserIdentity(), default, false, ct)
                .ConfigureAwait(false);
            ComplexTypeCoordinator coordinator = session.GetComplexTypes();
            using var encoder = new BinaryEncoder(session.MessageContext);
            encoder.WriteVariant(null, Variant.FromStructure(FirstVector()));
            using var decoder = new BinaryDecoder(
                encoder.CloseAndReturnBuffer()!, coordinator.Origin.Create(session.MessageContext));
            Variant original = decoder.ReadVariant(null);
            var message = new NotificationMessage
            {
                SequenceNumber = 31,
                NotificationData = [new ExtensionObject(new DataChangeNotification
                {
                    MonitoredItems = [new MonitoredItemNotification { Value = new DataValue(original) }]
                })]
            };
            int attempts = 0;
            bridge.BeforeDispatch = request =>
            {
                if (request is BrowseRequest && Interlocked.Increment(ref attempts) == 1)
                {
                    if (drop)
                    {
                        throw new ServiceResultException(StatusCodes.BadConnectionClosed);
                    }
                    session.InvalidateTypeMetadata();
                }
            };
            if (drop)
            {
                ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await session.MaterializeNotificationAsync(message, ct).ConfigureAwait(false))
                    .ConfigureAwait(false);
                Assert.That(failure!.Result, Is.TypeOf<NotificationConversionError>());
                Assert.That(((NotificationConversionError)failure.Result).GenerationRetired, Is.True);
                Assert.That(coordinator.IsCurrent, Is.True);
            }
            else
            {
                NotificationMessage result = await session.MaterializeNotificationAsync(message, ct)
                    .ConfigureAwait(false);
                Assert.That(result.SequenceNumber, Is.EqualTo(31u));
                Assert.That(result.NotificationData[0].TryGetValue(out DataChangeNotification? change), Is.True);
                ExtensionObject body = change!.MonitoredItems[0].Value.WrappedValue.GetExtensionObject();
                Assert.That(Decoded(body, "notification").TypeId, Is.EqualTo(ModelTypes.Vector));
            }
            Assert.That(attempts, Is.Positive);
            Assert.That(original.GetExtensionObject().TryGetAsBinary(out _), Is.True);
        }

        /// <summary>
        /// A newly registered vector codec handles the next read or explicit resolution without changing raw data.
        /// </summary>
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        [CancelAfter(60_000)]
        public async Task ApplicationCodecRegisteredAfterBootstrapTakesPrecedenceAsync(
            ComplexTypeMode delivery, CancellationToken ct)
        {
            using var bridge = new BinaryBridge(m_host.Server, m_endpoint);
            using HttpsTransportChannel channel = await OpenChannelAsync(bridge, ct).ConfigureAwait(false);
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                ComplexTypes = new ClientComplexTypeOptions { Mode = delivery }
            };
            await using ISession session = factory.Create(channel, m_client.Config,
                new ConfiguredEndpoint(null, m_endpoint, channel.EndpointConfiguration));
            await session.OpenAsync(delivery.ToString(), 60_000, new UserIdentity(), default, false, ct)
                .ConfigureAwait(false);
            var id = ExpandedNodeId.ToNodeId(Nodes.Data_Static_Structure_VectorStructure, session.NamespaceUris);
            DataValue first = await session.ReadValueAsync(id, ct).ConfigureAwait(false);
            ExtensionObject body = first.WrappedValue.GetExtensionObject();
            Assert.That(body.TryGetValue(out TestData.Vector? _), Is.False);
            session.Factory.Builder.AddEncodeableType<TestData.Vector>().Commit();
            Assert.That(session.Factory.ContainsEncodeableType(ModelTypes.Vector), Is.True);
            if (delivery == ComplexTypeMode.Explicit)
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

        /// <summary>
        /// Builds a mixed structure array containing both a nested structure and a matrix of vector types.
        /// </summary>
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

        /// <summary>
        /// Creates the reference option set with a selectable high byte and the server's valid-bit mask.
        /// </summary>
        private static ReferenceFeaturesOptionSet Features(byte high)
        {
            return new()
            {
                Value = ByteString.From(0x05, high),
                ValidBits = ByteString.From(0xFF, 0x03)
            };
        }

        /// <summary>
        /// Creates the vector used to check fractional and negative coordinates.
        /// </summary>
        private static TestData.Vector FirstVector()
        {
            return new() { X = 1.25, Y = -2.5, Z = 8 };
        }

        /// <summary>
        /// Creates a distinct vector with a zero coordinate to check array order and default values.
        /// </summary>
        private static TestData.Vector SecondVector()
        {
            return new() { X = -9, Y = 0, Z = 3.5 };
        }

        /// <summary>
        /// Selects the active coordinate of a union, including the case with no active field.
        /// </summary>
        private static VectorUnion Union(uint selector)
        {
            return new()
            {
                SwitchField = (VectorUnionFields)selector,
                X = -4.5,
                Y = 0,
                Z = 9.75
            };
        }

        /// <summary>
        /// Applies a presence mask to distinguish absent coordinates from present zero values.
        /// </summary>
        private static VectorWithOptionalFields Optional(uint mask)
        {
            return new()
            {
                EncodingMask = mask,
                X = -11.25,
                Y = 6.5,
                Z = 0
            };
        }

        /// <summary>
        /// Builds scalar and array fields for each member of the vector family.
        /// </summary>
        private static MultipleVectors Nested()
        {
            return new()
            {
                Vector = FirstVector(),
                VectorUnion = Union(3),
                VectorWithOptionalFields = Optional(5),
                VectorArray = [SecondVector(), FirstVector()],
                VectorUnionArray = [Union(2), Union(0), Union(3), Union(1)],
                VectorWithOptionalFieldsArray = [Optional(7), Optional(0), Optional(5)]
            };
        }

        /// <summary>
        /// Pairs a server variable and its declared type with the value expected on both reads.
        /// </summary>
        private sealed record Sample(ExpandedNodeId Id, ExpandedNodeId DataType, Variant Expected);

        /// <summary>
        /// Supplies unsupported definitions, denied access and a type limit for dictionary fallback tests.
        /// </summary>
        private static IEnumerable<TestCaseData> DictionaryCases()
        {
            yield return new TestCaseData(ComplexTypeMode.OnDemand, StatusCodes.BadAttributeIdInvalid, 256);
            yield return new TestCaseData(ComplexTypeMode.Explicit, StatusCodes.BadNotSupported, 256);
            yield return new TestCaseData(ComplexTypeMode.OnDemand, StatusCodes.BadUserAccessDenied, 256);
            yield return new TestCaseData(ComplexTypeMode.OnDemand, StatusCodes.BadAttributeIdInvalid, 1);
        }

        /// <summary>
        /// Opens a binary HTTPS channel through the in-memory handler instead of a network listener.
        /// </summary>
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

        /// <summary>
        /// Compares cold and warm reads and verifies that discovery never fetches application values again.
        /// </summary>
        private async Task ReadTwiceAsync(ComplexTypeMode mode, CancellationToken ct, params Sample[] samples)
        {
            using var bridge = new BinaryBridge(m_host.Server, m_endpoint);
            using HttpsTransportChannel channel = await OpenChannelAsync(bridge, ct).ConfigureAwait(false);
            int loads = 0;
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                ComplexTypes = mode == ComplexTypeMode.Full ? new() { Mode = mode } : new ClientComplexTypeOptions
                {
                    Mode = mode,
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
            Assert.That(bridge.Browses, Is.Zero);
            await session.OpenAsync(mode.ToString(), 60_000, new UserIdentity(), default, false, ct)
                .ConfigureAwait(false);
            var saved = new List<(BaseVariableState Node, Variant Value, VariableValueSource Source)>();
            try
            {
                Assert.That(bridge.SessionCreated, Is.True);
                Assert.That(bridge.Browses, mode == ComplexTypeMode.Full ? Is.Positive : Is.Zero);
                AssertFactory(session, mode == ComplexTypeMode.Full);
                Assert.That(loads, Is.Zero);

                ArrayOf<ReadValueId> items = PrepareNodes(session.NamespaceUris, samples, saved);
                bool discover = mode != ComplexTypeMode.Full && samples.Any(s => !Bodies(s.Expected).IsEmpty);
                await ReadAsync(cold: true).ConfigureAwait(false);
                await ReadAsync(cold: false).ConfigureAwait(false);
                if (mode != ComplexTypeMode.Full)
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
                    AssertDiscovery(cold && discover && mode == ComplexTypeMode.OnDemand);
                    await CheckResponseAsync(session.MessageContext, mode, samples, response, cold, pass, ct)
                        .ConfigureAwait(false);
                    AssertDiscovery(cold && discover);

                    void AssertDiscovery(bool expected)
                    {
                        // Resolving the retained copies must not re-read the application values.
                        Assert.That(bridge.Reads, Is.EqualTo(reads + 1), pass);
                        AssertFactory(session, mode == ComplexTypeMode.Full);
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

        /// <summary>
        /// Restores the original values and value sources of the variables replaced for a test.
        /// </summary>
        private static void RestoreNodes(
            List<(BaseVariableState Node, Variant Value, VariableValueSource Source)> saved)
        {
            foreach ((BaseVariableState node, Variant value, VariableValueSource source) in saved)
            {
                node.Value = value;
                node.ValueSource = source;
            }
        }

        /// <summary>
        /// Installs deterministic values on matching server nodes and builds the corresponding read requests.
        /// </summary>
        private ArrayOf<ReadValueId> PrepareNodes(NamespaceTable namespaces, Sample[] samples,
            List<(BaseVariableState Node, Variant Value, VariableValueSource Source)> saved)
        {
            TestDataNodeManager manager = m_host.Server.CurrentInstance.NodeManager.AsyncNodeManagers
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

        /// <summary>
        /// Checks every result before resolution and verifies that edits leave the retained envelopes intact.
        /// </summary>
        private async Task CheckResponseAsync(IServiceMessageContext client, ComplexTypeMode mode, Sample[] samples,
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
                if (mode == ComplexTypeMode.Explicit)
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
                if (mode == ComplexTypeMode.Explicit && value.TypeInfo.BuiltInType == BuiltInType.ExtensionObject)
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
            if (mode == ComplexTypeMode.Explicit)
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

        /// <summary>
        /// Checks whether the session factory exposes model types, including types outside the current batch.
        /// </summary>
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

        /// <summary>
        /// Enumerates the structure bodies in a scalar or array, excluding integer enumerations.
        /// </summary>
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

        /// <summary>
        /// Returns the retained bytes after confirming that the client context cannot decode the body implicitly.
        /// </summary>
        private static ByteString AssertOpaque(ExtensionObject body, IServiceMessageContext context, string path)
        {
            Assert.That(body.TryGetAsBinary(out ByteString bytes), Is.True, path);
            Assert.That(bytes.IsEmpty, Is.False, path);
            Assert.That(body.TryGetValue(out IEncodeable? _, context), Is.False, path);
            return bytes;
        }

        /// <summary>
        /// Compares original and edited fields with the generated models and checks both sides of a binary round trip.
        /// </summary>
        private void CheckSample(IServiceMessageContext client, ComplexTypeMode mode, Sample sample, Variant actual,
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
                        Is.EqualTo(mode == ComplexTypeMode.Full), element);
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
                    if (mode == ComplexTypeMode.Full)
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

        /// <summary>
        /// Requires an already decoded body and identifies the failing field by its path.
        /// </summary>
        private static IEncodeable Decoded(ExtensionObject body, string path)
        {
            Assert.That(body.TryGetValue(out IEncodeable? decoded), Is.True, path);
            return decoded!;
        }

        /// <summary>
        /// Recursively compares type identifiers, active fields and nested values with the expected model.
        /// </summary>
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
                        var values = cells.ToArrayOf();
                        var models = scalar.VariantValue.GetStructureMatrix<IEncodeable>().ToArrayOf();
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

        /// <summary>
        /// Isolated directory for the client and server certificate stores.
        /// </summary>
        private readonly string m_pkiRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        /// <summary>
        /// Reference server fixture shared by the delivery modes.
        /// </summary>
        private ServerFixture<InMemoryServer> m_host = null!;

        /// <summary>
        /// Client configuration used to open a fresh session for each case.
        /// </summary>
        private ClientFixture m_client = null!;

        /// <summary>
        /// Telemetry shared by the server, client and in-memory transport.
        /// </summary>
        private ITelemetryContext m_telemetry = null!;

        /// <summary>
        /// Anonymous binary endpoint advertised by the reference server.
        /// </summary>
        private EndpointDescription m_endpoint = null!;

        /// <summary>
        /// Reference server variable containing the feature flags.
        /// </summary>
        private static readonly ExpandedNodeId s_features =
            new("DataAccess_OptionSet_Features", ReferenceNamespaces.ReferenceServer);

        /// <summary>
        /// Data type identifier expected for the feature flags.
        /// </summary>
        private static readonly ExpandedNodeId s_optionSetType =
            new("ReferenceFeaturesOptionSet", ReferenceNamespaces.ReferenceServer);

        /// <summary>
        /// Feature names in the order of their bit positions.
        /// </summary>
        private static readonly string[] s_featureNames =
        [
            "Reading", "Writing", "Subscribing", "Browsing", "Calling",
            "History", "Events", "Alarms", "Diagnostics", "Redundancy"
        ];

        /// <summary>
        /// Features enabled in the server's original value.
        /// </summary>
        private static readonly string[] s_setFeatures = ["Reading", "Subscribing", "Diagnostics"];

        /// <summary>
        /// Features expected after setting the redundancy bit.
        /// </summary>
        private static readonly string[] s_editedFeatures = [.. s_setFeatures, "Redundancy"];

        /// <summary>
        /// Shape of the vector matrix nested in a Variant.
        /// </summary>
        private static readonly int[] s_matrixDimensions = [2, 3];

        /// <summary>
        /// Coordinate names used to inspect dynamic vector fields.
        /// </summary>
        private static readonly string[] s_coordinates = ["X", "Y", "Z"];

        /// <summary>
        /// Scalar and array fields expected in a multiple-vector structure.
        /// </summary>
        private static readonly string[] s_nestedFields =
        [
            "Vector", "VectorUnion", "VectorWithOptionalFields",
            "VectorArray", "VectorUnionArray", "VectorWithOptionalFieldsArray"
        ];

        /// <summary>
        /// Exposes the real service dispatcher without opening a network listener.
        /// </summary>
        private sealed class InMemoryServer : ReferenceServer
        {
            /// <summary>
            /// Creates a reference server using the fixture's telemetry context.
            /// </summary>
            public InMemoryServer(ITelemetryContext telemetry)
                : base(telemetry)
            {
            }

            /// <summary>
            /// Gets the dispatcher that handles binary requests from the in-memory channel.
            /// </summary>
            public EndpointBase Endpoint { get; private set; } = null!;

            /// <summary>
            /// Creates the dispatcher and disposes the unused transport listener.
            /// </summary>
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

        /// <summary>
        /// Routes binary HTTPS requests to the in-memory server and counts value reads and discovery operations.
        /// </summary>
        private sealed class BinaryBridge : HttpMessageHandler, IOpcUaHttpClientFactory
        {
            /// <summary>
            /// Associates the server endpoint with a single binary channel context.
            /// </summary>
            public BinaryBridge(InMemoryServer server, EndpointDescription endpoint)
            {
                m_server = server;
                m_channel = new SecureChannelContext(Guid.NewGuid().ToString(), endpoint, RequestEncoding.Binary);
            }

            /// <summary>
            /// Gets the status substituted for DataTypeDefinition reads to exercise dictionary fallback.
            /// </summary>
            public StatusCode DefinitionStatus { get; init; }

            /// <summary>
            /// Invoked after decoding the request and before the in-memory server handles it.
            /// </summary>
            public Action<IServiceRequest>? BeforeDispatch { get; set; }

            /// <summary>
            /// Gets or sets the nodes counted as application reads, or an empty list to count all timestamped reads.
            /// </summary>
            public ArrayOf<NodeId> ApplicationNodes { get; set; }

            /// <summary>
            /// Gets the number of browse requests for the OPC Binary Schema type system.
            /// </summary>
            public int DictionaryBrowses => Volatile.Read(ref m_dictionaryBrowses);

            /// <summary>
            /// Gets the number of matching application read requests, regardless of batch size.
            /// </summary>
            public int Reads => Volatile.Read(ref m_reads);

            /// <summary>
            /// Gets attribute reads issued by type discovery, excluding value reads such as keep-alive.
            /// </summary>
            public int MetadataReads => Volatile.Read(ref m_metadataReads);

            /// <summary>
            /// Gets the combined number of Browse and BrowseNext requests.
            /// </summary>
            public int Browses => Volatile.Read(ref m_browses);

            /// <summary>
            /// Gets a value indicating whether a CreateSession request reached the handler.
            /// </summary>
            public bool SessionCreated { get; private set; }

            /// <summary>
            /// Gets the HTTP client created for the in-memory channel, if any.
            /// </summary>
            public HttpClient? Client { get; private set; }

            /// <summary>
            /// Reuses one HTTP client so every request passes through this handler.
            /// </summary>
            public HttpClient CreateClient(string name)
            {
                return Client ??= new HttpClient(this, disposeHandler: false);
            }

            /// <summary>
            /// Dispatches binary requests and optionally substitutes errors for DataTypeDefinition results.
            /// </summary>
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
#if NET8_0_OR_GREATER
                using Stream stream = await request.Content!.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
                using Stream stream = await request.Content!.ReadAsStreamAsync().ConfigureAwait(false);
#endif
                IServiceRequest service = BinaryDecoder.DecodeMessage<IServiceRequest>(stream, m_server.MessageContext);
                BeforeDispatch?.Invoke(service);
                if (service is CreateSessionRequest)
                {
                    SessionCreated = true;
                }
                if (service is ReadRequest attributes &&
                    attributes.NodesToRead.Contains(item => item.AttributeId != Attributes.Value))
                {
                    Interlocked.Increment(ref m_metadataReads);
                }
                if (service is ReadRequest { TimestampsToReturn: TimestampsToReturn.Both } values &&
                    (ApplicationNodes.IsEmpty ||
                        values.NodesToRead.Contains(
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
                if (DefinitionStatus != StatusCodes.Good &&
                    service is ReadRequest read &&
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

            /// <summary>
            /// Releases the shared HTTP client when the handler is disposed.
            /// </summary>
            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Client?.Dispose();
                }
                base.Dispose(disposing);
            }

            /// <summary>
            /// Server whose message context and dispatcher handle each request.
            /// </summary>
            private readonly InMemoryServer m_server;

            /// <summary>
            /// Channel identity supplied to the service dispatcher across requests.
            /// </summary>
            private readonly SecureChannelContext m_channel;

            /// <summary>
            /// Count of matching read requests received by the handler.
            /// </summary>
            private int m_reads;

            /// <summary>Count of metadata reads.</summary>
            private int m_metadataReads;

            /// <summary>
            /// Count of initial and continuation browse requests.
            /// </summary>
            private int m_browses;

            /// <summary>
            /// Count of browse requests targeting the binary dictionary root.
            /// </summary>
            private int m_dictionaryBrowses;
        }
    }
}
