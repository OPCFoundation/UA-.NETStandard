// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Client.ComplexTypes.Tests
{
    /// <summary>
    /// Load Type System tests.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class TypeSystemClientTest : IUAClient
    {
        public ISession Session { get; private set; } = null!;
        private ServerFixture<ReferenceServer> m_serverFixture = null!;
#pragma warning disable NUnit1032 // An IDisposable field/property should be Disposed in a TearDown method
        private ClientFixture m_clientFixture = null!;
#pragma warning restore NUnit1032 // An IDisposable field/property should be Disposed in a TearDown method
        private ReferenceServer m_server = null!;
        private readonly string m_uriScheme;
        private ITelemetryContext m_telemetry = null!;
        private string m_pkiRoot = null!;
        private Uri m_url = null!;

        /// <summary>
        /// for test that fetched and browsed node count match
        /// </summary>
        private int m_fetchedNodesCount;
        private int m_browsedNodesCount;

        public TypeSystemClientTest()
        {
            m_uriScheme = Utils.UriSchemeOpcTcp;
        }

        public TypeSystemClientTest(string uriScheme)
        {
            m_uriScheme = uriScheme;
        }

        /// <summary>
        /// Set up a Server and a Client instance.
        /// </summary>
        [OneTimeSetUp]
        public Task OneTimeSetUpAsync()
        {
            m_fetchedNodesCount = -1;
            m_browsedNodesCount = -1;

            return OneTimeSetUpAsync(NUnitTelemetryContext.Create());
        }

        /// <summary>
        /// Setup a server and client fixture.
        /// </summary>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        private async Task OneTimeSetUpAsync(ITelemetryContext telemetry)
        {
            // pki directory root for test runs.
            m_telemetry = telemetry;
            m_pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();

            // start Ref server
            m_serverFixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                UriScheme = m_uriScheme,
                SecurityNone = true,
                AutoAccept = true,
                AllNodeManagers = true,
                OperationLimits = true
            };

            m_server = await m_serverFixture.StartAsync(m_pkiRoot)
                .ConfigureAwait(false);

            m_clientFixture = new ClientFixture(telemetry);

            await m_clientFixture.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            m_clientFixture.Config.TransportQuotas!.MaxMessageSize = 4 * 1024 * 1024;
            m_url = new Uri(
                m_uriScheme +
                "://localhost:" +
                m_serverFixture.Port.ToString(CultureInfo.InvariantCulture));
            try
            {
                Session = await m_clientFixture
                    .ConnectAsync(m_url, SecurityPolicies.Basic256Sha256)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Assert.Ignore(
                    $"OneTimeSetup failed to create session, tests skipped. Error: {e.Message}");
            }
        }

        /// <summary>
        /// Tear down the Server and the Client.
        /// </summary>
        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (Session != null)
            {
                await Session.CloseAsync().ConfigureAwait(false);
                Session.Dispose();
                Session = null!;
            }
            await m_serverFixture.StopAsync().ConfigureAwait(false);
            m_clientFixture?.Dispose();
            m_server?.Dispose();
        }

        /// <summary>
        /// Managed connections use the final per-connection policy and only the corresponding registered loader.
        /// </summary>
        [TestCase(ComplexTypeMode.Manual)]
        [TestCase(ComplexTypeMode.Full)]
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        [CancelAfter(60_000)]
        public async Task ManagedComplexTypePolicySelectsOneLoaderAsync(ComplexTypeMode mode, CancellationToken ct)
        {
            var services = new ServiceCollection();
            var full = new Mock<IComplexTypeSystemFactory>(MockBehavior.Strict);
            full.Setup(f => f.Create(It.IsAny<ISession>()))
                .Returns((ISession session) => ComplexTypeSystem.Create(session, m_telemetry));
            services.AddSingleton(full.Object);
            int batches = 0;
            services.AddSingleton<Func<IComplexTypeFactory>>(() =>
            {
                Interlocked.Increment(ref batches);
                return new DefaultComplexTypeFactory();
            });
            services.AddOpcUa().AddManagedClient(options => options.Configuration = m_clientFixture.Config);
            await using ServiceProvider provider = services.BuildServiceProvider();
            IManagedSessionFactory factory = provider.GetRequiredService<IManagedSessionFactory>();
            await using ManagedSession client = await factory.ConnectAsync(
                Session.ConfiguredEndpoint,
                builder =>
                {
                    if (mode != ComplexTypeMode.OnDemand)
                    {
                        builder.WithComplexTypes(mode);
                    }
                    if (mode == ComplexTypeMode.Full)
                    {
                        // A matching factory policy must not conflict with the loader supplied by DI.
                        builder.UseSessionFactory(new DefaultSessionFactory(m_telemetry)
                        {
                            ComplexTypes = new() { Mode = mode }
                        });
                    }
                }, ct).ConfigureAwait(false);

            Assert.That(client.ComplexTypes.Mode, Is.EqualTo(mode));
            Assert.That(client.Factory.ContainsEncodeableType(TestData.DataTypeIds.Vector),
                Is.EqualTo(mode == ComplexTypeMode.Full));
            Assert.That(batches, Is.Zero);
            var id = ExpandedNodeId.ToNodeId(TestData.VariableIds.Data_Static_Structure_VectorStructure,
                client.NamespaceUris);
            DataValue sample = await client.ReadValueAsync(id, ct).ConfigureAwait(false);
            Assert.That(sample.WrappedValue.TryGetValue(out ExtensionObject body), Is.True);
            Assert.That(body.TryGetAsBinary(out _),
                Is.EqualTo(mode is ComplexTypeMode.Manual or ComplexTypeMode.Explicit));
            Assert.That(batches, mode == ComplexTypeMode.OnDemand ? Is.Positive : Is.Zero);
            if (mode == ComplexTypeMode.Explicit)
            {
                body = await body.ResolveAsync(ct).ConfigureAwait(false);
                Assert.That(batches, Is.Positive);
            }
            if (mode != ComplexTypeMode.Manual)
            {
                Assert.That(body.TryGetValue(out IEncodeable? decoded), Is.True);
                Assert.That(decoded!.TypeId, Is.EqualTo(TestData.DataTypeIds.Vector));
            }
            full.Verify(f => f.Create(It.IsAny<ISession>()),
                mode == ComplexTypeMode.Full ? Times.Once() : Times.Never());
        }

        /// <summary>
        /// Recreating a standalone session loads the model once for the new session, not again for its subscriptions.
        /// </summary>
        [Test]
        [CancelAfter(60_000)]
        public async Task FullDiscoveryRunsOncePerServerSessionAsync(CancellationToken ct)
        {
            var loads = new ConcurrentQueue<(NodeId SessionId, IEncodeableFactory Factory)>();
            var loader = new Mock<IComplexTypeSystemFactory>(MockBehavior.Strict);
            loader.Setup(f => f.Create(It.IsAny<ISession>()))
                .Callback<ISession>(owner => loads.Enqueue((owner.SessionId, owner.Factory)))
                .Returns((ISession session) => ComplexTypeSystem.Create(session, m_telemetry));
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                ComplexTypes = new ClientComplexTypeOptions
                {
                    Mode = ComplexTypeMode.Full,
                    SystemFactory = loader.Object
                }
            };
            await using ISession client = await factory.CreateAsync(
                m_clientFixture.Config, Session.ConfiguredEndpoint, false, "Full", 60_000,
                new UserIdentity(), default, ct).ConfigureAwait(false);
            NodeId original = client.SessionId;
            loader.Verify(f => f.Create(client), Times.Once);
            IEncodeableFactory originalFactory = client.Factory;
            var session = (Session)client;
            await session.RecreateInPlaceAsync(ct: ct).ConfigureAwait(false);
            Assert.That(client.SessionId, Is.Not.EqualTo(original));
            // Recovery lends the loader a generation-bound session and returns before discovery finishes.
            await TestPolling.WaitUntilAsync(() => session.BackgroundWork.PendingCount == 0,
                timeoutMessage: "Full discovery did not finish after session recreation.").ConfigureAwait(false);
            loader.Verify(f => f.Create(It.IsAny<ISession>()), Times.Exactly(2));
            (NodeId SessionId, IEncodeableFactory Factory)[] observed = loads.ToArray();
            Assert.That(observed[0].SessionId, Is.EqualTo(original));
            Assert.That(observed[0].Factory, Is.SameAs(originalFactory));
            Assert.That(observed[1].SessionId, Is.EqualTo(client.SessionId));
            Assert.That(observed[1].Factory, Is.SameAs(client.Factory));
            Assert.That(client.Factory.ContainsEncodeableType(TestData.DataTypeIds.Vector), Is.True);
        }

        /// <summary>
        /// The first monitored value must obey the session contract even if speculative
        /// discovery has not finished when Publish returns.
        /// </summary>
        [TestCase(ComplexTypeMode.OnDemand, false)]
        [TestCase(ComplexTypeMode.Explicit, false)]
        [TestCase(ComplexTypeMode.OnDemand, true)]
        [TestCase(ComplexTypeMode.Explicit, true)]
        [CancelAfter(60_000)]
        public async Task LazyFirstMonitoredStructureAsync(
            ComplexTypeMode delivery, bool bridge, CancellationToken ct)
        {
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                SubscriptionEngineFactory = bridge
                    ? DefaultSubscriptionEngineFactory.Instance
                    : ClassicSubscriptionEngineFactory.Instance,
                ComplexTypes = new ClientComplexTypeOptions { Mode = delivery }
            };
            await using ISession client = await factory.CreateAsync(
                m_clientFixture.Config, Session.ConfiguredEndpoint, false, delivery.ToString(), 60_000,
                new UserIdentity(), default, ct).ConfigureAwait(false);
            var first = new TaskCompletionSource<DataValue>(TaskCreationOptions.RunContinuationsAsynchronously);
            ((Session)client).ComplexTypeDeliveryFailed += (_, failure) =>
                first.TrySetException(failure.Error.GetServiceResultException());
            using var subscription = new TestableSubscription(m_telemetry)
            {
                PublishingEnabled = true,
                PublishingInterval = 100,
                KeepAliveCount = 10,
                LifetimeCount = 100
            };
            var item = new TestableMonitoredItem(subscription.DefaultItem)
            {
                StartNodeId = ExpandedNodeId.ToNodeId(
                    TestData.VariableIds.Data_Static_Structure_VectorStructure, client.NamespaceUris),
                SamplingInterval = 100
            };
            item.Notification += (source, _) =>
            {
                foreach (DataValue sample in source.DequeueValues())
                {
                    first.TrySetResult(sample);
                }
            };
            subscription.AddItem(item);
            Assert.That(client.AddSubscription(subscription), Is.True);
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            DataValue value = await first.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out ExtensionObject body), Is.True);
            Assert.That(body.TryGetAsBinary(out ByteString _), Is.EqualTo(delivery == ComplexTypeMode.Explicit));
            if (delivery == ComplexTypeMode.Explicit)
            {
                body = await body.ResolveAsync(ct).ConfigureAwait(false);
            }
            Assert.That(body.TryGetValue(out IEncodeable? decoded), Is.True);
            Assert.That(decoded, Is.InstanceOf<IStructure>());
            Assert.That(decoded!.TypeId, Is.EqualTo(TestData.DataTypeIds.Vector));
            await client.RemoveSubscriptionAsync(subscription, ct).ConfigureAwait(false);
            await client.CloseAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// A cold read of a server-defined type uses a private factory. Resolving one sample
        /// must not affect the next one, even on the same session.
        /// </summary>
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        [CancelAfter(60_000)]
        public async Task LazyReadOfServerDefinedStructureAsync(ComplexTypeMode delivery, CancellationToken ct)
        {
            int loads = 0;
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                ComplexTypes = new ClientComplexTypeOptions
                {
                    Mode = delivery,
                    TypeBuilderFactory = () =>
                    {
                        Interlocked.Increment(ref loads);
                        return new DefaultComplexTypeFactory();
                    }
                }
            };
            await using ISession client = await factory.CreateAsync(
                m_clientFixture.Config, Session.ConfiguredEndpoint, false, delivery.ToString(), 60_000,
                new UserIdentity(), default, ct).ConfigureAwait(false);
            // The scalar fixture's random Variant can introduce an unrelated, unregistered encoding.
            var id = ExpandedNodeId.ToNodeId(TestData.VariableIds.Data_Static_Structure_VectorStructure,
                client.NamespaceUris);
            Assert.That(id.IsNull, Is.False);
            Assert.That(client.Factory.ContainsEncodeableType(TestData.DataTypeIds.Vector), Is.False);
            ExtensionObject original = default;
            for (int i = 0; i < 2; i++)
            {
                var elapsed = Stopwatch.StartNew();
                DataValue sample = await client.ReadValueAsync(id, ct).ConfigureAwait(false);
                TimeSpan read = elapsed.Elapsed;
                Assert.That(sample.WrappedValue.TryGetValue(out ExtensionObject body), Is.True);
                if (delivery == ComplexTypeMode.Explicit)
                {
                    original = body;
                    Assert.That(body.TryGetAsBinary(out ByteString _), Is.True);
                    Assert.That(loads, Is.EqualTo(i));
                    elapsed.Restart();
                    body = await body.ResolveAsync(ct).ConfigureAwait(false);
                    Assert.That(original.TryGetValue(out IEncodeable? _, client.MessageContext), Is.False);
                }
                TimeSpan resolve = delivery == ComplexTypeMode.Explicit ? elapsed.Elapsed : TimeSpan.Zero;
                TestContext.Out.WriteLine("{0} sample {1}: read {2:F2} ms, explicit resolve {3:F2} ms, loads {4}",
                    delivery, i, read.TotalMilliseconds, resolve.TotalMilliseconds, loads);
                Assert.That(loads, Is.EqualTo(1));
                Assert.That(body.TryGetValue(out IEncodeable? value), Is.True);
                Assert.That(value, Is.InstanceOf<IStructure>());
                var fields = (IStructure)value!;
                fields["X"] = Variant.From(42.5);
                Assert.That(fields["X"].TryGetValue(out double edited), Is.True);
                Assert.That(edited, Is.EqualTo(42.5));
                Assert.That(client.Factory.ContainsEncodeableType(value.TypeId), Is.False);
                using var writer = new BinaryEncoder(client.MessageContext);
                writer.WriteExtensionObject(null, body);
                using var reader = new BinaryDecoder(writer.CloseAndReturnBuffer()!, client.MessageContext);
                ExtensionObject encoded = reader.ReadExtensionObject(null);
                Assert.That(encoded.TypeId, Is.EqualTo(value.BinaryEncodingId));
                Assert.That(encoded.TryGetAsBinary(out ByteString bytes), Is.True);
                Assert.That(bytes.IsEmpty, Is.False);
            }
            await client.CloseAsync(ct).ConfigureAwait(false);
            if (delivery == ComplexTypeMode.Explicit)
            {
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await original.ResolveAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            }
        }

        /// <summary>
        /// Local delivery failure happens after both wire batches, not on the first result.
        /// </summary>
        [Test]
        [CancelAfter(60_000)]
        public async Task LazyDeliveryFailurePreservesAllReadBatchesAsync(CancellationToken ct)
        {
            var factory = new DefaultSessionFactory(m_telemetry)
            {
                ComplexTypes = new ClientComplexTypeOptions
                {
                    Mode = ComplexTypeMode.OnDemand,
                    MaxBodiesPerDelivery = 1
                }
            };
            await using ISession client = await factory.CreateAsync(
                m_clientFixture.Config, Session.ConfiguredEndpoint, false, "BatchedRead", 60_000,
                new UserIdentity(), default, ct).ConfigureAwait(false);
            client.OperationLimits.MaxNodesPerRead = 1;
            var item = new ReadValueId
            {
                AttributeId = Attributes.Value,
                NodeId = ExpandedNodeId.ToNodeId(
                    TestData.VariableIds.Data_Static_Structure_VectorStructure, client.NamespaceUris)
            };
            ComplexTypeDeliveryException? failure = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await client.ReadAsync(null, 0, TimestampsToReturn.Both, [item, item], ct)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            var response = (ReadResponse)failure.Response;
            Assert.That(response.Results.Count, Is.EqualTo(2));
            for (int i = 0; i < response.Results.Count; i++)
            {
                Assert.That(StatusCode.IsGood(response.Results[i].StatusCode), Is.True);
                Assert.That(response.Results[i].WrappedValue.GetExtensionObject().TryGetAsBinary(out _), Is.True);
            }
            await client.CloseAsync(ct).ConfigureAwait(false);
        }

        [Test]
        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, false, true)]
        public async Task LoadTypeSystemAsync(
            bool onlyEnumTypes,
            bool disableDataTypeDefinition,
            bool disableDataTypeDictionary)
        {
            var typeSystem = ComplexTypeSystem.Create(Session, new ComplexTypeBuilderFactory(), m_telemetry);
            Assert.That(typeSystem, Is.Not.Null);
            typeSystem.DisableDataTypeDefinition = disableDataTypeDefinition;
            typeSystem.DisableDataTypeDictionary = disableDataTypeDictionary;

            bool success = await typeSystem.LoadAsync(onlyEnumTypes, true).ConfigureAwait(false);
            Assert.That(success, Is.True);

            IReadOnlyList<XmlQualifiedName> types = typeSystem.GetDefinedTypes();
            TestContext.Out.WriteLine("Types loaded: {0} ", types.Count);
            foreach (XmlQualifiedName type in types)
            {
                TestContext.Out.WriteLine("Type: {0} ", type);
            }

            foreach (ExpandedNodeId dataTypeId in typeSystem.GetDefinedDataTypeIds())
            {
                NodeIdDictionary<DataTypeDefinition> definitions = typeSystem
                    .GetDataTypeDefinitionsForDataType(
                        dataTypeId);
                Assert.That(definitions, Is.Not.Empty);
                Type type = Session.Factory.GetSystemType(dataTypeId)!;
                Assert.That(type, Is.Not.Null);

                var localTypeId = ExpandedNodeId.ToNodeId(dataTypeId, Session.NamespaceUris);
                if (type.IsEnum)
                {
                    Assert.That(definitions, Has.Count.EqualTo(1));
                    Assert.That(definitions.First().Value, Is.InstanceOf<EnumDefinition>());
                    Assert.That(definitions.First().Key, Is.EqualTo(localTypeId));
                }
                else if (typeof(OptionSet).IsAssignableFrom(type))
                {
                    // Part 3 5.8.3: a subtype of OptionSet is described by an EnumDefinition.
                    Assert.That(definitions[localTypeId], Is.InstanceOf<EnumDefinition>());
                }
                else
                {
                    Assert.That(definitions[localTypeId], Is.InstanceOf<StructureDefinition>());
                }
            }
        }

        [Test]
        [DependsOnTest(nameof(LoadTypeSystemAsync), AllowFailure = true)]
        public async Task BrowseComplexTypesServerAsync()
        {
            var samples = new ClientSamples(m_telemetry, null, null, true);
            var complexTypeSystem = ComplexTypeSystem.Create(Session, new ComplexTypeBuilderFactory(), m_telemetry);
            await samples.LoadTypeSystemAsync(complexTypeSystem, default).ConfigureAwait(false);

            ArrayOf<ReferenceDescription> referenceDescriptions = await samples
                .BrowseFullAddressSpaceAsync(this, ObjectIds.RootFolder)
                .ConfigureAwait(false);

            TestContext.Out.WriteLine("References: {0}", referenceDescriptions.Count);
            m_browsedNodesCount = referenceDescriptions.Count;

            ArrayOf<NodeId> variableIds =
                referenceDescriptions
                    .Filter(r => r.NodeClass == NodeClass.Variable)
                    .ConvertAll(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris));

            TestContext.Out.WriteLine("VariableIds: {0}", variableIds.Count);

            (ArrayOf<DataValue> values, ArrayOf<ServiceResult> serviceResults) =
                await samples.ReadAllValuesAsync(this, variableIds).ConfigureAwait(false);

            int ii = 0;
            foreach (ServiceResult serviceResult in serviceResults)
            {
                ServiceResult result = serviceResults[ii++];
                Assert.That(
                    ServiceResult.IsGood(serviceResult) ||
                    serviceResult.StatusCode == StatusCodes.BadNotReadable ||
                    serviceResult.StatusCode == StatusCodes.BadUserAccessDenied,
                    Is.True,
                    $"Expected good result, but received {serviceResult}");
            }
        }

        [Test]
        [DependsOnTest(nameof(BrowseComplexTypesServerAsync), AllowFailure = true)]
        public async Task FetchComplexTypesServerAsync()
        {
            var samples = new ClientSamples(m_telemetry, null, null, true);
            var complexTypeSystem = ComplexTypeSystem.Create(Session, new ComplexTypeBuilderFactory(), m_telemetry);
            await samples.LoadTypeSystemAsync(complexTypeSystem, default).ConfigureAwait(false);

            IList<INode> allNodes = await samples
                .FetchAllNodesNodeCacheAsync(this, ObjectIds.RootFolder, true, false, false)
                .ConfigureAwait(false);

            TestContext.Out.WriteLine("References: {0}", allNodes.Count);

            m_fetchedNodesCount = allNodes.Count;

            var variableIds =
                allNodes
                    .Where(r =>
                        r.NodeClass == NodeClass.Variable &&
                        r is VariableNode v &&
                        v.DataType.NamespaceIndex != 0)
                    .Select(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris))
                    .ToList();

            TestContext.Out.WriteLine("VariableIds: {0}", variableIds.Count);

            (ArrayOf<DataValue> values, ArrayOf<ServiceResult> serviceResults) =
                await samples.ReadAllValuesAsync(this, variableIds).ConfigureAwait(false);

            foreach (ServiceResult serviceResult in serviceResults)
            {
                Assert.That(ServiceResult.IsGood(serviceResult), Is.True, serviceResult.ToString());
            }

            // check if complex type is properly decoded
            bool testFailed = false;
            for (int ii = 0; ii < values.Count; ii++)
            {
                DataValue value = values[ii];
                NodeId variableId = variableIds[ii];
                var variableExpandedNodeId = NodeId.ToExpandedNodeId(
                    variableId,
                    Session.NamespaceUris);
                if (allNodes.FirstOrDefault(
                        n => n.NodeId == variableId) is VariableNode variableNode &&
                    variableNode.DataType.NamespaceIndex != 0)
                {
                    TestContext.Out.WriteLine("Check for custom type: {0}", variableNode);
                    var fullTypeId = NodeId.ToExpandedNodeId(
                        variableNode.DataType,
                        Session.NamespaceUris);
                    Type? type = Session.Factory.GetSystemType(fullTypeId);
                    if (type == null)
                    {
                        // check for opaque type
                        NodeId superType =
                            await Session.NodeCache.FindSuperTypeAsync(fullTypeId).ConfigureAwait(false);
                        NodeId lastGoodType = variableNode.DataType;
                        while (!superType.IsNull && superType != DataTypes.BaseDataType)
                        {
                            if (superType == DataTypeIds.Structure)
                            {
                                testFailed = true;
                                break;
                            }
                            lastGoodType = superType;
                            superType =
                                await Session.NodeCache.FindSuperTypeAsync(superType).ConfigureAwait(false);
                        }

                        if (testFailed)
                        {
                            TestContext.Out.WriteLine(
                                "-- Variable: {0} complex type unavailable --> {1}",
                                variableNode.NodeId,
                                variableNode.DataType);
                            (_, _) = await samples.ReadAllValuesAsync(this, [variableId])
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            TestContext.Out.WriteLine(
                                "-- Variable: {0} opaque typeid --> {1}",
                                variableNode.NodeId,
                                lastGoodType);
                        }
                        continue;
                    }

                    if (value.WrappedValue.TryGetValue(out ExtensionObject extensionObject) &&
                        extensionObject.TryGetValue(out IEncodeable? encodeable))
                    {
                        Type valueType = encodeable.GetType();
                        if (valueType != type)
                        {
                            testFailed = true;
                            TestContext.Out.WriteLine(
                                "Variable: {0} type is decoded as ExtensionObject --> {1}",
                                variableNode,
                                value.WrappedValue);
                            (_, _) = await samples.ReadAllValuesAsync(this, [variableId])
                                .ConfigureAwait(false);
                        }
                        continue;
                    }

                    if (value.WrappedValue.TryGetValue(out ArrayOf<ExtensionObject> array))
                    {
                        foreach (ExtensionObject valueItem in array.ToList())
                        {
                            if (valueItem.TryGetValue(out encodeable!))
                            {
                                Type valueType = encodeable.GetType();
                                if (valueType != type)
                                {
                                    testFailed = true;
                                    TestContext.Out.WriteLine(
                                        "Variable: {0} type is decoded as ExtensionObject --> {1}",
                                        variableNode,
                                        valueItem);
                                    (_, _) = await samples.ReadAllValuesAsync(this, [variableId])
                                        .ConfigureAwait(false);
                                }
                            }
                        }
                    }
                }
            }

            if (testFailed)
            {
                Assert.Fail(
                    "Test failed, unknown or undecodable complex type detected. See log for information.");
            }
        }

        [Test]
        [DependsOnTest(nameof(FetchComplexTypesServerAsync), AllowFailure = true)]
        public void ValidateFetchedAndBrowsedNodesMatch()
        {
            if (m_browsedNodesCount < 0 || m_fetchedNodesCount < 0)
            {
                Assert.Ignore("The browse or fetch test did not run.");
            }
            // The Browse and Fetch traversals run sequentially against a live
            // server. Diagnostic and session-state nodes (e.g.
            // Server.ServerDiagnostics.SessionDiagnosticsArray entries) can
            // come and go between the two calls, so a small drift is
            // expected. Anything more than a handful of nodes is a real
            // structural mismatch.
            Assert.That(
                Math.Abs(m_browsedNodesCount - m_fetchedNodesCount),
                Is.LessThanOrEqualTo(8),
                "Browsed=" + m_browsedNodesCount + ", Fetched=" + m_fetchedNodesCount);
        }

        [Test]
        [DependsOnTest(nameof(ValidateFetchedAndBrowsedNodesMatch), AllowFailure = true)]
        public async Task ReadWriteScalarVariableTypeAsync()
        {
            var samples = new ClientSamples(m_telemetry, null, null, true);
            var complexTypeSystem = ComplexTypeSystem.Create(Session, new ComplexTypeBuilderFactory(), m_telemetry);
            await samples.LoadTypeSystemAsync(complexTypeSystem, default).ConfigureAwait(false);

            // test the static version of the structure
            ExpandedNodeId structureVariable = TestData.VariableIds
                .Data_Static_Structure_ScalarStructure;
            Assert.That(structureVariable.IsNull, Is.False);
            var nodeId = ExpandedNodeId.ToNodeId(structureVariable, Session.NamespaceUris);
            Assert.That(nodeId.IsNull, Is.False);
            Node node = await Session.ReadNodeAsync(nodeId).ConfigureAwait(false);
            Assert.That(node, Is.Not.Null);
            Assert.That(node, Is.InstanceOf<VariableNode>());
            DataValue dataValue = await Session.ReadValueAsync(nodeId).ConfigureAwait(false);
            Assert.That(dataValue.IsNull, Is.False);

            // test the accessor to the complex types
            Assert.That(dataValue.WrappedValue.TryGetValue(out ExtensionObject extensionObject), Is.True);
            Assert.That(extensionObject.TryGetValue(out IEncodeable? encodeable), Is.True);
            Assert.That(encodeable, Is.Not.Null);
            var complexType = encodeable as IComplexTypeProperties;
            Assert.That(complexType, Is.Not.Null);

            // list properties
            TestContext.Out.WriteLine("{0} Properties", complexType.GetPropertyCount());
            foreach (ComplexTypePropertyInfo property in complexType.GetPropertyEnumerator())
            {
                TestContext.Out.WriteLine(
                    "{0}:{1:20}: Type: {2}: ValueRank: {3} Value: {4}",
                    property.Order,
                    property.Name,
                    property.PropertyType.Name,
                    property.ValueRank,
                    complexType[property.Name].ToString());
            }

            complexType["ByteValue"] = (byte)0;
            complexType["StringValue"] = "badbeef";
            complexType["NumberValue"] = new Variant((uint)3210);
            complexType["IntegerValue"] = new Variant((long)54321);
            complexType["UIntegerValue"] = new Variant((ulong)12345);

            // without the TimestampWrite access level bit only a null
            // SourceTimestamp may be written (OPC 10000-3 8.57).
            var dataWriteValue = new DataValue(
                dataValue.WrappedValue,
                StatusCodes.Good);

            // write value back
            ArrayOf<WriteValue> writeValues =
            [
                new WriteValue
                {
                    NodeId = nodeId,
                    AttributeId = Attributes.Value,
                    Value = dataWriteValue
                }
            ];

            WriteResponse response = await Session
                .WriteAsync(null, writeValues, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(response, Is.Not.Null);
            Assert.That(response.Results.IsNull, Is.False);
            TestContext.Out.WriteLine(new ServiceResult(response.Results[0]).StatusCode);
            TestContext.Out.WriteLine(response.Results[0].ToString());
            Assert.That(StatusCode.IsGood(response.Results[0]), Is.True);

            // read back written values
            dataValue = await Session.ReadValueAsync(nodeId).ConfigureAwait(false);
            Assert.That(dataValue.IsNull, Is.False);

            Assert.That(dataValue.WrappedValue.TryGetValue(out extensionObject), Is.True);
            Assert.That(extensionObject.TryGetValue(out encodeable!), Is.True);
            Assert.That(encodeable, Is.Not.Null);
            complexType = encodeable as IComplexTypeProperties;
            Assert.That(complexType, Is.Not.Null);

            // list properties
            TestContext.Out.WriteLine("{0} Properties", complexType.GetPropertyCount());
            foreach (ComplexTypePropertyInfo property in complexType.GetPropertyEnumerator())
            {
                TestContext.Out.WriteLine(
                    "{0}:{1:20}: Type: {2}: ValueRank: {3} Value: {4}",
                    property.Order,
                    property.Name,
                    property.GetType().Name,
                    property.ValueRank,
                    complexType[property.Name].ToString());
            }

            Assert.That(complexType["ByteValue"], Is.EqualTo(new Variant((byte)0)));
            Assert.That(complexType["StringValue"], Is.EqualTo(new Variant("badbeef")));
            Assert.That(complexType["NumberValue"], Is.EqualTo(new Variant((uint)3210)));
            Assert.That(complexType["IntegerValue"], Is.EqualTo(new Variant((long)54321)));
            Assert.That(complexType["UIntegerValue"], Is.EqualTo(new Variant((ulong)12345)));
        }
    }
}
