// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// What the host of a raw provider passes on to the provider, and what it answers itself.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class NodeProviderHostTests
    {
        private static readonly string[] s_stopAndDispose = ["stop", "dispose"];
        private static readonly NodeId s_nodeId = new("Speed", 2);
        private static readonly NodeId s_foreignId = new("Foreign", 3);

        private static readonly ExpandedNodeId s_remoteId = new(
            "Remote", 0, "urn:opcfoundation.org:tests:remote", 1);

        private Mock<IServerInternal> m_server = null!;
        private INodeProviderContext m_context = null!;
        private OperationContext m_operationContext = null!;

        [SetUp]
        public void SetUp()
        {
            m_server = new Mock<IServerInternal>();
            m_server.SetupGet(c => c.Telemetry).Returns(NUnitTelemetryContext.Create());
            m_server.SetupGet(c => c.NamespaceUris).Returns(new NamespaceTable());
            m_context = m_server.Object.AsNodeProviderContext();
            m_operationContext = new OperationContext(
                new RequestHeader(), null, RequestType.Browse, RequestLifetime.None);
        }

        [TearDown]
        public void TearDown()
        {
            m_operationContext.Dispose();
        }

        private IAsyncNodeManager Host(INodeProvider provider)
        {
            return NodeProviders.Host(m_context, provider, new ApplicationConfiguration());
        }

        /// <summary>
        /// The provider gets the context of the request. The host reads the sampling interval itself,
        /// so whether the user may read it makes no difference.
        /// </summary>
        [Test]
        public async Task MonitoringServicesReachAMonitoringProviderAsync()
        {
            using var cancellation = new CancellationTokenSource();
            CancellationToken ct = cancellation.Token;
            var provider = new Mock<IMonitoringNodeProvider>(MockBehavior.Strict);
            IAsyncNodeManager host = Host(provider.Object);
            var ids = new MonitoredItemIdFactory();
            var options = new MonitoredItemTransferOptions { DeferInitialValues = true };
            ReadOnlyMemory<MonitoredItemCreateOperation> create = CreateItem(out _);
            ReadOnlyMemory<MonitoredItemOperation> items = Items(out _);
            SetupMetadata(provider, NodeClass.Variable);
            provider.Setup(p => p.ReadAsync(
                It.Is<OperationContext>(context => context.IsServerInitiated && context.Session == null),
                0,
                It.Is<ReadOnlyMemory<ReadOperation>>(operations => AsksForTheSamplingInterval(operations)),
                ct)).Throws<InvalidOperationException>();
            provider.Setup(p => p.CreateMonitoredItemsAsync(
                m_operationContext,
                It.Is<IProviderMonitoredItemFactory>(factory =>
                    factory.SubscriptionId == 7 &&
                    factory.PublishingInterval.Equals(250.0) &&
                    factory.TimestampsToReturn == TimestampsToReturn.Server),
                create,
                ct)).Returns(default(ValueTask));
            provider.Setup(p => p.SetMonitoringModeAsync(
                m_operationContext, MonitoringMode.Sampling, items, ct)).Returns(default(ValueTask));
            provider.Setup(p => p.TransferMonitoredItemsAsync(
                m_operationContext, true, items, options, ct)).Returns(default(ValueTask));
            provider.Setup(p => p.DeleteMonitoredItemsAsync(
                m_operationContext, items, ct)).Returns(default(ValueTask));

            await host.CreateMonitoredItemsAsync(
                m_operationContext, 7, 250, TimestampsToReturn.Server, create, false, ids, ct).ConfigureAwait(false);
            await host.SetMonitoringModeAsync(
                m_operationContext, MonitoringMode.Sampling, items, ct).ConfigureAwait(false);
            await host.TransferMonitoredItemsAsync(
                m_operationContext, true, items, options, ct).ConfigureAwait(false);
            await host.DeleteMonitoredItemsAsync(m_operationContext, items, ct).ConfigureAwait(false);

            provider.VerifyAll();
            provider.VerifyNoOtherCalls();
        }

        private static bool AsksForTheSamplingInterval(ReadOnlyMemory<ReadOperation> operations)
        {
            return operations.Length == 1 &&
                operations.Span[0].Request.AttributeId == Attributes.MinimumSamplingInterval;
        }

        /// <summary>
        /// A provider has no way to adopt an item after a restart, so a durable one is refused.
        /// </summary>
        [Test]
        public async Task DurableMonitoredItemsDoNotReachTheProviderAsync()
        {
            var provider = new Mock<IMonitoringNodeProvider>(MockBehavior.Strict);
            IAsyncNodeManager host = Host(provider.Object);
            MonitoredItemCreateOperation[] create = CreateItem(out ServiceResult[] errors);

            await host.CreateMonitoredItemsAsync(
                m_operationContext, 7, 250, TimestampsToReturn.Server, create, true, new MonitoredItemIdFactory())
                .ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            provider.VerifyNoOtherCalls();
        }

        /// <summary>
        /// The host checks the values of the items its factory created only. The others leave
        /// nothing behind, also when the provider or an item fails while it is deleted.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ItemsTheFactoryDidNotCreateAreRefusedAndDeletedAsync(bool deletionFails)
        {
            var items = new[] { new Mock<IMonitoredItem>(), new Mock<IMonitoredItem>() };
            items[0].Setup(item => item.Dispose()).Throws<InvalidOperationException>();
            var deleted = new List<IMonitoredItem>();
            var provider = new Mock<IMonitoringNodeProvider>();
            SetupMetadata(provider, NodeClass.Variable);
            provider.Setup(p => p.CreateMonitoredItemsAsync(
                It.IsAny<OperationContext>(), It.IsAny<IProviderMonitoredItemFactory>(),
                It.IsAny<ReadOnlyMemory<MonitoredItemCreateOperation>>(), It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, IProviderMonitoredItemFactory _,
                    ReadOnlyMemory<MonitoredItemCreateOperation> operations, CancellationToken _) =>
                {
                    operations.Span[0].SetResult(items[0].Object);
                    operations.Span[1].SetResult(items[1].Object);
                    return default;
                });
            provider.Setup(p => p.DeleteMonitoredItemsAsync(
                It.IsAny<OperationContext>(), It.IsAny<ReadOnlyMemory<MonitoredItemOperation>>(),
                It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, ReadOnlyMemory<MonitoredItemOperation> operations, CancellationToken _) =>
                {
                    foreach (MonitoredItemOperation operation in operations.Span)
                    {
                        deleted.Add(operation.MonitoredItem);
                    }
                    return deletionFails ? throw new InvalidOperationException("The backend is gone.") : default;
                });
            IAsyncNodeManager host = Host(provider.Object);
            MonitoredItemCreateOperation[] create = CreateItems(2, out ServiceResult[] errors);

            await host.CreateMonitoredItemsAsync(
                m_operationContext, 7, 250, TimestampsToReturn.Server, create, false, new MonitoredItemIdFactory())
                .ConfigureAwait(false);

            Assert.That(
                errors.Select(error => error.StatusCode), Is.All.EqualTo((StatusCode)StatusCodes.BadNotSupported));
            Assert.That(create.Select(operation => operation.MonitoredItem), Is.All.Null);
            Assert.That(deleted, Is.EqualTo(items.Select(item => item.Object)));
            foreach (Mock<IMonitoredItem> item in items)
            {
                item.Verify(refused => refused.Dispose(), Times.Once);
            }
        }

        /// <summary>
        /// The items of a provider have the sampling interval the server revises for those of every
        /// other node manager, also after a modification. A node that reports continuously has none, and
        /// NaN tells nothing about the node.
        /// </summary>
        [TestCase(10.0, 100.0, null, Attributes.Value, 100.0)]
        [TestCase(150.0, 100.0, null, Attributes.Value, 150.0)]
        [TestCase(-1.0, 100.0, null, Attributes.Value, 250.0)]
        [TestCase(10.0, 100.0, 120.0, Attributes.Value, 120.0)]
        [TestCase(10.0, 0.0, 120.0, Attributes.Value, 120.0)]
        [TestCase(10.0, 100.0, -1.0, Attributes.Value, 100.0)]
        [TestCase(10.0, 100.0, 0.0, Attributes.Value, 10.0)]
        [TestCase(10.0, 100.0, 0.0, Attributes.DisplayName, 100.0)]
        [TestCase(10.0, 100.0, double.NaN, Attributes.Value, 100.0)]
        public async Task ItemsHaveTheSamplingIntervalTheServerSupportsAsync(
            double chosen, double supported, double? minimum, uint attributeId, double expected)
        {
            using var queues = new MonitoredItemQueueFactory(NUnitTelemetryContext.Create());
            ISampledDataChangeMonitoredItem? item = null;
            var seen = new List<double>();
            (IAsyncNodeManager host, _) = CreateMonitoringHost(
                queues,
                (items, operations) =>
                {
                    item = items.Create(operations[0], chosen, 5);
                    seen.Add(item.SamplingInterval);
                },
                (items, operations) =>
                {
                    items.Modify(operations[0], chosen, 5);
                    seen.Add(item!.SamplingInterval);
                },
                new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration { MinSupportedSamplingInterval = supported }
                },
                minimum);
            MonitoredItemCreateRequest[] requests = CreateRequests(1);
            requests[0].ItemToMonitor = new ReadValueId { NodeId = s_nodeId, AttributeId = attributeId };

            await host.CreateMonitoredItemsAsync(
                m_operationContext, 7, 250, TimestampsToReturn.Both, CreateItems(requests, out _), false,
                new MonitoredItemIdFactory()).ConfigureAwait(false);
            using ISampledDataChangeMonitoredItem created = item!;
            var subscription = new Mock<ISubscription>();
            subscription.SetupGet(s => s.PublishingInterval).Returns(250);
            created.SubscriptionCallback = subscription.Object;
            MonitoredItemModifyOperation[] modify = NodeManagerOperations.CreateMonitoredItemModify(
                [new MonitoredItemModifyRequest()], [created], out _, out ServiceResult[] errors);
            await host.ModifyMonitoredItemsAsync(m_operationContext, TimestampsToReturn.Both, modify)
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            Assert.That(seen, Is.EqualTo(new[] { expected, expected }));
        }

        /// <summary>
        /// An item lives longer than the request that created it, so it does not hold on to it.
        /// </summary>
        [Test]
        public async Task ItemsDoNotKeepTheRequestThatCreatedThemAsync()
        {
            using var queues = new MonitoredItemQueueFactory(NUnitTelemetryContext.Create());
            (ISampledDataChangeMonitoredItem item, WeakReference request) = await CreateAsync(queues)
                .ConfigureAwait(false);
            using (item)
            {
                for (int ii = 0; ii < 10 && request.IsAlive; ii++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
                Assert.That(request.IsAlive, Is.False);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private async Task<(ISampledDataChangeMonitoredItem Item, WeakReference Request)> CreateAsync(
            MonitoredItemQueueFactory queues)
        {
            ISampledDataChangeMonitoredItem? item = null;
            WeakReference? request = null;
            (IAsyncNodeManager host, _) = CreateMonitoringHost(queues, (items, operations) =>
            {
                item = items.Create(operations[0], 100, 5);
                request = new WeakReference(items);
            });
            await host.CreateMonitoredItemsAsync(
                m_operationContext, 7, 250, TimestampsToReturn.Both, CreateItem(out _), false,
                new MonitoredItemIdFactory()).ConfigureAwait(false);
            return (item!, request!);
        }

        /// <summary>
        /// The result of an operation has to be the item the factory created for it. The items of the
        /// request that are no result are deleted, also when the provider reports an error for them. A client
        /// does not get an item the provider reports without creating it.
        /// </summary>
        [Test]
        public async Task ItemsAreAcceptedForTheirOwnOperationOnlyAsync()
        {
            using var queues = new MonitoredItemQueueFactory(NUnitTelemetryContext.Create());
            var created = new List<ISampledDataChangeMonitoredItem>();
            Action<IProviderMonitoredItemFactory, MonitoredItemCreateOperation[]>? create = null;
            (IAsyncNodeManager host, List<IMonitoredItem> deleted) = CreateMonitoringHost(
                queues, (items, operations) => create!(items, operations));

            // the results are swapped.
            create = (items, operations) =>
            {
                CreateAll(items, operations);
                operations[0].SetResult(created[1]);
                operations[1].SetResult(created[0]);
            };
            await ExpectAsync([StatusCodes.BadNotSupported, StatusCodes.BadNotSupported], [null, null], [0, 1])
                .ConfigureAwait(false);

            // one item is the result of both.
            create = (items, operations) =>
            {
                CreateAll(items, operations);
                operations[1].SetResult(created[0]);
            };
            await ExpectAsync([StatusCodes.Good, StatusCodes.BadNotSupported], [0, null], [1]).ConfigureAwait(false);

            // an item is replaced by another one of the same operation.
            create = (items, operations) =>
            {
                CreateAll(items, operations);
                created.Add(items.Create(operations[0], 100, 5));
            };
            await ExpectAsync([StatusCodes.Good, StatusCodes.Good], [2, 1], [0]).ConfigureAwait(false);

            // the provider fails after it created an item.
            create = (items, operations) =>
            {
                CreateAll(items, operations);
                operations[1].SetError(StatusCodes.BadTooManyMonitoredItems);
            };
            await ExpectAsync([StatusCodes.Good, StatusCodes.BadTooManyMonitoredItems], [0, null], [1])
                .ConfigureAwait(false);

            // the provider reports an item that it did not create.
            create = (items, operations) =>
            {
                created.Add(items.Create(operations[0], 100, 5));
                operations[1].SetError(null);
            };
            await ExpectAsync([StatusCodes.Good, StatusCodes.BadNotSupported], [0, null], []).ConfigureAwait(false);

            void CreateAll(IProviderMonitoredItemFactory items, MonitoredItemCreateOperation[] operations)
            {
                foreach (MonitoredItemCreateOperation operation in operations)
                {
                    created.Add(items.Create(operation, 100, 5));
                }
            }

            async Task ExpectAsync(StatusCode[] statusCodes, int?[] results, int[] removed)
            {
                created.Clear();
                deleted.Clear();
                MonitoredItemCreateOperation[] operations = CreateItems(2, out ServiceResult[] errors);
                await host.CreateMonitoredItemsAsync(
                    m_operationContext, 7, 250, TimestampsToReturn.Both, operations, false, new MonitoredItemIdFactory())
                    .ConfigureAwait(false);

                Assert.That(errors.Select(error => error.StatusCode), Is.EqualTo(statusCodes));
                Assert.That(
                    operations.Select(operation => operation.MonitoredItem),
                    Is.EqualTo(results.Select(index => index == null ? null : created[index.Value])));
                Assert.That(deleted, Is.EquivalentTo(removed.Select(index => created[index])));
                foreach (ISampledDataChangeMonitoredItem item in created)
                {
                    item.Dispose();
                }
            }
        }

        /// <summary>
        /// An item of another request is no result, but it is not deleted either: it belongs to the
        /// subscription of that request. The factory works for its own request only.
        /// </summary>
        [Test]
        public async Task ItemsOfAnotherRequestAreRefusedAndKeptAsync()
        {
            using var queues = new MonitoredItemQueueFactory(NUnitTelemetryContext.Create());
            IProviderMonitoredItemFactory? factory = null;
            ISampledDataChangeMonitoredItem? item = null;
            MonitoredItemCreateOperation[] first = CreateItem(out ServiceResult[] firstErrors);
            Exception? mismatch = null;
            (IAsyncNodeManager host, List<IMonitoredItem> deleted) = CreateMonitoringHost(queues, (items, operations) =>
            {
                if (item == null)
                {
                    factory = items;
                    item = items.Create(operations[0], 0, 5);
                    return;
                }
                mismatch = Assert.Catch(() => items.Create(first[0], 100, 5));
                operations[0].SetResult(item);
            });
            await CreateAsync(first).ConfigureAwait(false);
            MonitoredItemCreateOperation[] second = CreateItem(out ServiceResult[] secondErrors);
            await CreateAsync(second).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(firstErrors[0]), Is.True);
            Assert.That(secondErrors[0].StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotSupported));
            Assert.That(second[0].MonitoredItem, Is.Null);
            Assert.That(deleted, Is.Empty);
            Assert.That(mismatch, Is.TypeOf<ArgumentException>());
            Assert.That(() => factory!.Create(first[0], 100, 5), Throws.InvalidOperationException);

            // still in use.
            item!.SetMonitoringMode(MonitoringMode.Reporting);
            item.QueueValue(new DataValue(Variant.From(1.0)), null!);
            Assert.That(item.IsReadyToPublish, Is.True);
            item.Dispose();

            ValueTask CreateAsync(MonitoredItemCreateOperation[] operations)
            {
                return host.CreateMonitoredItemsAsync(
                    m_operationContext, 7, 250, TimestampsToReturn.Both, operations, false, new MonitoredItemIdFactory());
            }
        }

        /// <summary>
        /// A client in the process can use the same objects for two requests. Their operations are
        /// different ones nevertheless, for the factory and for the modifier.
        /// </summary>
        [Test]
        public async Task OperationOfARequestWithTheSameParametersIsRefusedAsync()
        {
            using var queues = new MonitoredItemQueueFactory(NUnitTelemetryContext.Create());
            MonitoredItemCreateRequest[] requests = CreateRequests(1);
            MonitoredItemCreateOperation[] other = CreateItems(requests, out _);
            MonitoredItemCreateOperation[] operations = CreateItems(requests, out ServiceResult[] errors);
            ISampledDataChangeMonitoredItem? item = null;
            MonitoredItemModifyRequest[] modifyRequests =
            [
                new MonitoredItemModifyRequest { RequestedParameters = new MonitoringParameters { QueueSize = 3 } }
            ];
            MonitoredItemModifyOperation[]? otherModify = null;
            var refused = new List<Exception?>();
            (IAsyncNodeManager host, _) = CreateMonitoringHost(
                queues,
                (items, created) =>
                {
                    refused.Add(Assert.Catch(() => items.Create(other[0], 100, 5)));
                    item = items.Create(created[0], 100, 5);
                },
                (items, modified) =>
                {
                    refused.Add(Assert.Catch(() => items.Modify(otherModify![0], 100, 3)));
                    items.Modify(modified[0], 100, 3);
                });

            await host.CreateMonitoredItemsAsync(
                m_operationContext, 7, 250, TimestampsToReturn.Both, operations, false, new MonitoredItemIdFactory())
                .ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);

            otherModify = NodeManagerOperations.CreateMonitoredItemModify(modifyRequests, [item!], out _, out _);
            MonitoredItemModifyOperation[] modify = NodeManagerOperations.CreateMonitoredItemModify(
                modifyRequests, [item!], out _, out ServiceResult[] modifyErrors);
            await host.ModifyMonitoredItemsAsync(m_operationContext, TimestampsToReturn.Both, modify)
                .ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(modifyErrors[0]), Is.True);
            Assert.That(item!.QueueSize, Is.EqualTo(3));

            Assert.That(refused, Has.Count.EqualTo(2));
            Assert.That(refused, Is.All.TypeOf<ArgumentException>());
            Assert.That(other[0].MonitoredItem, Is.Null);
            item.Dispose();
        }

        /// <summary>
        /// The references of all node managers reach every host at startup, so one its provider cannot
        /// keep is no error there.
        /// </summary>
        [Test]
        public void DeclaredReferencesTheProviderCannotKeepDoNotFailTheStart()
        {
            Mock<INodeProvider> provider = CreateProvider();
            provider.Setup(p => p.ResolveAsync(s_nodeId, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<NodeHandle?>(new NodeHandle { NodeId = s_nodeId }));
            IAsyncNodeManager host = Host(provider.Object);
            var references = new ExternalReferences();
            references.Add(s_nodeId, ReferenceTypeIds.Organizes, false, s_foreignId);
            references.Add(s_foreignId, ReferenceTypeIds.Organizes, true, s_nodeId);

            Assert.That(async () => await host.AddReferencesAsync(references).ConfigureAwait(false), Throws.Nothing);
        }

        /// <summary>
        /// A provider gets the references on the nodes it resolves. Another node manager can own
        /// nodes of the same namespace.
        /// </summary>
        [Test]
        public async Task ProviderGetsTheDeclaredReferencesOnItsOwnNodesAsync()
        {
            var sharedNamespaceId = new NodeId("Other", s_nodeId.NamespaceIndex);
            Mock<INodeProvider> provider = CreateProvider();
            provider.Setup(p => p.ResolveAsync(s_nodeId, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<NodeHandle?>(new NodeHandle { NodeId = s_nodeId }));
            var received = new List<ExternalReferences>();
            provider.As<IExternalReferenceTarget>()
                .Setup(t => t.AddReferencesAsync(It.IsAny<ExternalReferences>(), It.IsAny<CancellationToken>()))
                .Returns((ExternalReferences references, CancellationToken _) =>
                {
                    received.Add(references);
                    return default;
                });
            IAsyncNodeManager host = Host(provider.Object);
            IAsyncNodeManager publisher = Mock.Of<IAsyncNodeManager>();
            var foreign = new ExternalReferences(publisher);
            foreign.Add(s_foreignId, ReferenceTypeIds.Organizes, true, s_nodeId);
            foreign.Add(sharedNamespaceId, ReferenceTypeIds.Organizes, true, s_nodeId);

            await host.AddReferencesAsync(foreign).ConfigureAwait(false);
            Assert.That(received, Is.Empty);

            foreign.Add(s_nodeId, ReferenceTypeIds.Organizes, false, s_foreignId);
            foreign.Add(s_nodeId, ReferenceTypeIds.Organizes, false, sharedNamespaceId);
            await host.AddReferencesAsync(foreign).ConfigureAwait(false);

            ExternalReferences own = received.Single();
            Assert.That(own.Publisher, Is.SameAs(publisher));
            Assert.That(own.Sources, Is.EqualTo(new[] { s_nodeId }));
            Assert.That(
                own.Declared.Select(reference => reference.TargetId),
                Is.EqualTo(new ExpandedNodeId[] { s_foreignId, sharedNamespaceId }));
        }

        /// <summary>
        /// An attribute the node does not have, or a node that is gone, does not reach the provider.
        /// </summary>
        [Test]
        public async Task ItemsOnAttributesTheNodeDoesNotHaveDoNotReachTheProviderAsync()
        {
            Assert.That(
                await CreateAsync(NodeClass.Variable, Attributes.Executable).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.BadAttributeIdInvalid));
            Assert.That(
                await CreateAsync(NodeClass.Object, Attributes.Value).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.BadAttributeIdInvalid));
            Assert.That(
                await CreateAsync(null, Attributes.Value).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.BadNodeIdUnknown));

            async Task<StatusCode> CreateAsync(NodeClass? nodeClass, uint attributeId)
            {
                var provider = new Mock<IMonitoringNodeProvider>(MockBehavior.Strict);
                SetupMetadata(provider, nodeClass);
                IAsyncNodeManager host = Host(provider.Object);
                MonitoredItemCreateOperation[] create = NodeManagerOperations.CreateMonitoredItemCreate(
                    [
                        new MonitoredItemCreateRequest
                        {
                            ItemToMonitor = new ReadValueId { NodeId = s_nodeId, AttributeId = attributeId }
                        }
                    ],
                    [new NodeHandle { NodeId = s_nodeId }],
                    out _,
                    out _,
                    out ServiceResult[] errors);
                await host.CreateMonitoredItemsAsync(
                    m_operationContext, 7, 250, TimestampsToReturn.Server, create, false, new MonitoredItemIdFactory())
                    .ConfigureAwait(false);
                return errors[0].StatusCode;
            }
        }

        /// <summary>
        /// The host audits the writes it refuses and those the provider handled. The dispatcher
        /// audits a write the provider left alone.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task HostAuditsTheWritesAsync(bool auditing)
        {
            var events = new List<AuditWriteUpdateEventState>();
            var systemContext = new ServerSystemContext(Mock.Of<IServerInternal>(
                server => server.NamespaceUris == new NamespaceTable() && server.ServerUris == new StringTable()));
            m_server.SetupGet(c => c.Auditing).Returns(auditing);
            m_server.SetupGet(c => c.DefaultSystemContext).Returns(systemContext);
            m_server.SetupGet(c => c.DefaultAuditContext).Returns(systemContext);
            m_server.Setup(c => c.ReportAuditEvent(It.IsAny<ISystemContext>(), It.IsAny<AuditEventState>()))
                .Callback((ISystemContext _, AuditEventState e) => events.Add((AuditWriteUpdateEventState)e));
            var session = new Mock<ISession>();
            session.SetupGet(s => s.EffectiveIdentity).Returns(new UserIdentity());
            using var context = new OperationContext(
                new RequestHeader(), null!, RequestType.Write, RequestLifetime.None, session.Object);
            NodeId[] nodeIds = [new("ReadOnly", 2), new("Written", 2), new("Failed", 2), new("LeftAlone", 2)];
            var provider = new Mock<IWritableNodeProvider>();
            provider.Setup(p => p.GetMetadataAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()))
                .Returns((OperationContext? _, NodeHandle handle, CancellationToken _) =>
                    new ValueTask<NodeMetadata?>(new NodeMetadata(handle, handle.NodeId)
                    {
                        NodeClass = NodeClass.Variable,
                        AccessLevel = handle.NodeId == nodeIds[0]
                            ? AccessLevels.CurrentRead
                            : AccessLevels.CurrentReadOrWrite
                    }));
            provider.Setup(p => p.WriteAsync(
                It.IsAny<OperationContext>(), It.IsAny<ReadOnlyMemory<WriteOperation>>(), It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, ReadOnlyMemory<WriteOperation> operations, CancellationToken _) =>
                {
                    operations.Span[0].SetError(null);
                    operations.Span[1].SetError(StatusCodes.BadNoCommunication);
                    return default;
                });
            IAsyncNodeManager host = Host(provider.Object);
            WriteOperation[] writes = NodeManagerOperations.CreateWrite(
                Array.ConvertAll(nodeIds, nodeId => new WriteValue
                {
                    NodeId = nodeId,
                    AttributeId = Attributes.Value,
                    Value = new DataValue(Variant.From(1.0))
                }),
                Array.ConvertAll(nodeIds, nodeId => new NodeHandle { NodeId = nodeId }),
                out _);

            await host.WriteAsync(context, writes).ConfigureAwait(false);

            if (!auditing)
            {
                Assert.That(events, Is.Empty);
                return;
            }
            Assert.That(events, Has.Count.EqualTo(3));
            Assert.That(events[0].Status!.Value, Is.False);
            Assert.That(events[1].Status!.Value, Is.True);
            Assert.That(events[2].Status!.Value, Is.False);
            Assert.That(events[1].NewValue!.Value, Is.EqualTo(Variant.From(1.0)));

            // a failure of the provider is the outcome of the writes it has not answered.
            events.Clear();
            provider.Setup(p => p.WriteAsync(
                It.IsAny<OperationContext>(), It.IsAny<ReadOnlyMemory<WriteOperation>>(), It.IsAny<CancellationToken>()))
                .Throws(new ServiceResultException(StatusCodes.BadNoCommunication));
            WriteOperation[] failing = NodeManagerOperations.CreateWrite(
                [new WriteValue { NodeId = nodeIds[1], AttributeId = Attributes.Value, Value = new DataValue(Variant.From(1.0)) }],
                [new NodeHandle { NodeId = nodeIds[1] }],
                out _);
            Assert.That(
                async () => await host.WriteAsync(context, failing).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>());
            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0].Status!.Value, Is.False);
        }

        /// <summary>
        /// The node can become inaccessible for everybody while the provider finds out what the user may do.
        /// The provider is not asked for the operation then, although it still allows that user the access.
        /// </summary>
        [Test]
        public async Task AccessOfTheNodeThatEndsDuringTheLookupOfTheUserCountsAsync([Values] bool isWrite)
        {
            bool isRevoked = false;
            var provider = new Mock<IWritableNodeProvider>();
            provider.Setup(p => p.GetMetadataAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()))
                .Returns(async (OperationContext? user, NodeHandle handle, CancellationToken cancellationToken) =>
                {
                    if (user != null)
                    {
                        await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                        isRevoked = true;
                    }
                    return new NodeMetadata(handle, handle.NodeId)
                    {
                        NodeClass = NodeClass.Variable,
                        AccessLevel = user == null && isRevoked ? AccessLevels.None : AccessLevels.CurrentReadOrWrite
                    };
                });
            IAsyncNodeManager host = Host(provider.Object);
            var handle = new NodeHandle { NodeId = s_nodeId };
            ServiceResult[] errors = [ServiceResult.Good];

            if (isWrite)
            {
                WriteOperation[] writes = NodeManagerOperations.CreateWrite(
                    [new WriteValue { NodeId = s_nodeId, AttributeId = Attributes.Value, Value = new DataValue(Variant.From(1.0)) }],
                    [handle],
                    out errors);
                await host.WriteAsync(m_operationContext, writes).ConfigureAwait(false);
            }
            else
            {
                var batch = new OperationBatch<ReadValueId, DataValue>(
                    [new ReadValueId { NodeId = s_nodeId, AttributeId = Attributes.Value }],
                    [handle],
                    null,
                    new DataValue[1],
                    errors);
                await host.ReadAsync(m_operationContext, 0, new[] { new ReadOperation(batch, 0) }).ConfigureAwait(false);
            }

            Assert.That(
                errors[0].StatusCode,
                Is.EqualTo(isWrite ? StatusCodes.BadNotWritable : StatusCodes.BadNotReadable));
            provider.Verify(
                p => p.ReadAsync(
                    It.IsAny<OperationContext>(), It.IsAny<double>(), It.IsAny<ReadOnlyMemory<ReadOperation>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            provider.Verify(
                p => p.WriteAsync(
                    It.IsAny<OperationContext>(), It.IsAny<ReadOnlyMemory<WriteOperation>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// The method can belong to a node manager that has no <see cref="MethodState"/> for it. What that one
        /// says when the call is about to run counts, not what it said when the method was found.
        /// </summary>
        [Test]
        public async Task OwnerOfTheMethodIsAskedAgainBeforeTheCallAsync()
        {
            Func<NodeMetadata?> answer = () => Method(true);
            var owner = new Mock<IAsyncNodeManager>();
            owner.Setup(o => o.GetNodeMetadataAsync(
                It.IsAny<OperationContext>(), It.IsAny<NodeHandle>(), It.IsAny<BrowseResultMask>(),
                It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<NodeMetadata?>(answer()));
            var master = new Mock<IMasterNodeManager>();
            master.Setup(m => m.GetManagerHandleAsync(s_foreignId, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<(NodeHandle?, IAsyncNodeManager?)>(
                    (new NodeHandle { NodeId = s_foreignId }, owner.Object)));
            var server = new Mock<IServerInternal>();
            server.Setup(s => s.Telemetry).Returns(NUnitTelemetryContext.Create());
            server.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
            server.Setup(s => s.ServerUris).Returns(new StringTable());
            server.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));
            server.Setup(s => s.NodeManager).Returns(master.Object);
            server.Setup(s => s.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
            var provider = new Mock<ICallableNodeProvider>();
            provider.Setup(p => p.GetMetadataAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()))
                .Returns((OperationContext? _, NodeHandle handle, CancellationToken _) =>
                    new ValueTask<NodeMetadata?>(new NodeMetadata(handle, handle.NodeId) { NodeClass = NodeClass.Object }));
            provider.Setup(p => p.GetReferencesAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ArrayOf<ProviderReference>>(
                    [new ProviderReference(ReferenceTypeIds.HasComponent, false, s_foreignId)]));
            int calls = 0;
            provider.Setup(p => p.CallAsync(
                It.IsAny<OperationContext>(), It.IsAny<ReadOnlyMemory<CallOperation>>(), It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, ReadOnlyMemory<CallOperation> operations, CancellationToken _) =>
                {
                    calls++;
                    operations.Span[0].SetResult(new CallMethodResult { StatusCode = StatusCodes.Good });
                    return default;
                });
            IAsyncNodeManager host = NodeProviders.Host(
                server.Object.AsNodeProviderContext(), provider.Object, new ApplicationConfiguration());

            Assert.That(await CallAsync(() => Method(true)).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(
                await CallAsync(() => Method(false)).ConfigureAwait(false), Is.EqualTo(StatusCodes.BadNotExecutable));
            Assert.That(await CallAsync(() => null).ConfigureAwait(false), Is.EqualTo(StatusCodes.BadMethodInvalid));
            Assert.That(
                await CallAsync(() => throw new ServiceResultException(StatusCodes.BadNoCommunication))
                    .ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadNoCommunication));
            Assert.That(calls, Is.EqualTo(1));

            static NodeMetadata Method(bool executable)
            {
                return new NodeMetadata(new NodeHandle { NodeId = s_foreignId }, s_foreignId)
                {
                    NodeClass = NodeClass.Method,
                    BrowseName = new QualifiedName("Run", 2),
                    Executable = executable
                };
            }

            async Task<StatusCode> CallAsync(Func<NodeMetadata?> afterwards)
            {
                var request = new CallMethodRequest { ObjectId = s_nodeId, MethodId = s_foreignId };
                var handle = new NodeHandle { NodeId = s_nodeId };
                answer = () => Method(true);
                MethodState? method = await host.FindMethodStateAsync(m_operationContext, request, handle, null)
                    .ConfigureAwait(false);
                answer = afterwards;
                CallOperation[] operations = NodeManagerOperations.CreateCall(
                    [request], [handle], [method], out CallMethodResult[] results, out ServiceResult[] errors);
                await host.CallAsync(m_operationContext, operations).ConfigureAwait(false);
                return ServiceResult.IsBad(errors[0]) ? errors[0].StatusCode : results[0].StatusCode;
            }
        }

        /// <summary>
        /// The host audits the calls it refuses, without the arguments. The provider audits those it runs.
        /// </summary>
        [Test]
        public async Task HostAuditsTheCallsItRefusesAsync()
        {
            var events = new List<AuditUpdateMethodEventState>();
            var systemContext = new ServerSystemContext(Mock.Of<IServerInternal>(
                server => server.NamespaceUris == new NamespaceTable() && server.ServerUris == new StringTable()));
            m_server.SetupGet(c => c.Auditing).Returns(true);
            m_server.SetupGet(c => c.DefaultSystemContext).Returns(systemContext);
            m_server.SetupGet(c => c.DefaultAuditContext).Returns(systemContext);
            m_server.Setup(c => c.ReportAuditEvent(It.IsAny<ISystemContext>(), It.IsAny<AuditEventState>()))
                .Callback((ISystemContext _, AuditEventState e) => events.Add((AuditUpdateMethodEventState)e));
            var session = new Mock<ISession>();
            session.SetupGet(s => s.EffectiveIdentity).Returns(new UserIdentity());
            using var context = new OperationContext(
                new RequestHeader(), null!, RequestType.Call, RequestLifetime.None, session.Object);
            var received = new List<NodeId>();
            var provider = new Mock<ICallableNodeProvider>();
            provider.Setup(p => p.CallAsync(
                It.IsAny<OperationContext>(), It.IsAny<ReadOnlyMemory<CallOperation>>(), It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, ReadOnlyMemory<CallOperation> operations, CancellationToken _) =>
                {
                    foreach (CallOperation operation in operations.Span)
                    {
                        received.Add(operation.Method!.NodeId);
                        operation.SetResult(new CallMethodResult { StatusCode = StatusCodes.Good });
                    }
                    return default;
                });
            IAsyncNodeManager host = Host(provider.Object);
            MethodState?[] methods =
            [
                new MethodState(null) { NodeId = new NodeId("Run", 2), Executable = true, UserExecutable = true },
                new MethodState(null) { NodeId = new NodeId("Denied", 2), Executable = true, UserExecutable = false },
                null
            ];
            CallOperation[] calls = NodeManagerOperations.CreateCall(
                Array.ConvertAll(methods, method => new CallMethodRequest
                {
                    ObjectId = s_nodeId,
                    MethodId = method?.NodeId ?? s_foreignId,
                    InputArguments = [Variant.From("secret")]
                }),
                Array.ConvertAll(methods, _ => new NodeHandle { NodeId = s_nodeId }),
                methods,
                out CallMethodResult[] results,
                out ServiceResult[] errors);

            await host.CallAsync(context, calls).ConfigureAwait(false);

            Assert.That(received, Is.EqualTo(new[] { new NodeId("Run", 2) }));
            Assert.That(errors[1].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(errors[2].StatusCode, Is.EqualTo(StatusCodes.BadMethodInvalid));
            Assert.That(
                events.ConvertAll(e => e.MethodId!.Value),
                Is.EqualTo(new[] { new NodeId("Denied", 2), s_foreignId }));
            Assert.That(
                events.ConvertAll(e => (e.Status!.Value, e.InputArguments!.Value.Count)),
                Has.All.EqualTo((false, 0)));
        }

        /// <summary>
        /// A cleanup may remove a reference that is already gone, but not hide a failure.
        /// </summary>
        [Test]
        public async Task RemovingAReferenceThatIsGoneSucceedsAsync()
        {
            Mock<INodeProvider> provider = CreateProvider();
            Mock<IExternalReferenceTarget> target = provider.As<IExternalReferenceTarget>();
            target.SetupSequence(t => t.RemoveReferenceAsync(
                s_nodeId, ReferenceTypeIds.Organizes, false, s_foreignId, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true))
                .Returns(new ValueTask<bool>(false))
                .Throws(new ServiceResultException(StatusCodes.BadNoCommunication));
            IAsyncNodeManager host = Host(provider.Object);
            var handle = new NodeHandle { NodeId = s_nodeId };

            for (int ii = 0; ii < 2; ii++)
            {
                ServiceResult deleted = await host.DeleteReferenceAsync(
                    handle, ReferenceTypeIds.Organizes, false, s_foreignId, false).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(deleted), Is.True);
            }
            Assert.That(
                async () => await host.DeleteReferenceAsync(
                    handle, ReferenceTypeIds.Organizes, false, s_foreignId, false).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>());
        }

        [Test]
        public async Task ServicesNoProviderCanAnswerAreRefusedAsync()
        {
            IAsyncNodeManager host = Host(CreateProvider().Object);
            var handle = new NodeHandle { NodeId = s_nodeId };
            var item = new Mock<IEventMonitoredItem>();

            HistoryUpdateOperation[] updates = NodeManagerOperations.CreateHistoryUpdate(
                [new UpdateDataDetails { NodeId = s_nodeId }], [handle], out _, out ServiceResult[] errors);
            await host.HistoryUpdateAsync(m_operationContext, typeof(UpdateDataDetails), updates).ConfigureAwait(false);
            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported));

            ServiceResult subscribed = await host.SubscribeToEventsAsync(
                m_operationContext, handle, 1, item.Object, unsubscribe: false).ConfigureAwait(false);
            ServiceResult unsubscribed = await host.SubscribeToEventsAsync(
                m_operationContext, handle, 1, item.Object, unsubscribe: true).ConfigureAwait(false);
            Assert.That(subscribed.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            Assert.That(ServiceResult.IsGood(unsubscribed), Is.True);
            Assert.That(host.IsMultipleEventConsumerNode(s_nodeId), Is.False);

            Assert.That(host.AllowNodeManagement, Is.False);
            (ServiceResult added, NodeId addedId) = await host.AddNodeAsync(m_operationContext, new AddNodesItem())
                .ConfigureAwait(false);
            Assert.That(added.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(addedId.IsNull, Is.True);
            ServiceResult[] refused =
            [
                await host.DeleteNodeAsync(m_operationContext, new DeleteNodesItem()).ConfigureAwait(false),
                await host.AddReferenceAsync(m_operationContext, new AddReferencesItem()).ConfigureAwait(false),
                await host.DeleteReferenceAsync(m_operationContext, new DeleteReferencesItem()).ConfigureAwait(false)
            ];
            Assert.That(refused, Has.All.Property(nameof(ServiceResult.StatusCode))
                .EqualTo(StatusCodes.BadUserAccessDenied));

            // a provider that keeps no references of others does not delete one either.
            ServiceResult deleted = await host.DeleteReferenceAsync(
                handle, ReferenceTypeIds.Organizes, false, s_foreignId, false).ConfigureAwait(false);
            Assert.That(deleted.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
        }

        [Test]
        public async Task BrowseReturnsRemoteTargetsOnlyWithoutANodeClassFilterAsync()
        {
            IAsyncNodeManager host = Host(CreateProvider().Object);

            var all = new List<ReferenceDescription>();
            using (ContinuationPoint point = CreateContinuationPoint(nodeClassMask: 0))
            {
                Assert.That(await host.BrowseAsync(m_operationContext, point, all).ConfigureAwait(false), Is.Null);
            }
            Assert.That(all, Has.Count.EqualTo(1));
            Assert.That(all[0].NodeId, Is.EqualTo(s_remoteId));

            var objects = new List<ReferenceDescription>();
            using (ContinuationPoint point = CreateContinuationPoint(nodeClassMask: (uint)NodeClass.Object))
            {
                Assert.That(await host.BrowseAsync(m_operationContext, point, objects).ConfigureAwait(false), Is.Null);
            }
            Assert.That(objects, Is.Empty);
        }

        /// <summary>
        /// The next page goes on in the same references.
        /// </summary>
        [Test]
        public async Task BrowseGoesThroughTheReferencesOfTheProviderPageByPageAsync()
        {
            ExpandedNodeId[] expected = [.. Enumerable.Range(1, 1000).Select(
                index => new ExpandedNodeId((uint)index, 0, "urn:opcfoundation.org:tests:remote", 1))];
            ArrayOf<ProviderReference> references = Array.ConvertAll(
                expected, target => new ProviderReference(ReferenceTypeIds.Organizes, false, target));
            Mock<INodeProvider> provider = CreateProvider();
            provider.Setup(p => p.GetReferencesAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ArrayOf<ProviderReference>>(references));
            IAsyncNodeManager host = Host(provider.Object);
            using ContinuationPoint point = CreateContinuationPoint(nodeClassMask: 0);
            point.MaxResultsToReturn = 10;
            var targets = new List<ExpandedNodeId>();

            for (int page = 1; page <= 100; page++)
            {
                var found = new List<ReferenceDescription>();
                ContinuationPoint? next = await host.BrowseAsync(m_operationContext, point, found)
                    .ConfigureAwait(false);
                targets.AddRange(found.ConvertAll(reference => reference.NodeId));
                Assert.That(next, page < 100 ? Is.SameAs(point) : Is.Null);
            }

            Assert.That(targets, Is.EqualTo(expected));
            provider.Verify(p => p.GetReferencesAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public void BrowseRejectsViewsAndNodesThatAreGone()
        {
            Mock<INodeProvider> provider = CreateProvider();
            IAsyncNodeManager host = Host(provider.Object);

            using ContinuationPoint view = CreateContinuationPoint(nodeClassMask: 0);
            view.View = new ViewDescription { ViewId = s_foreignId };
            Assert.That(
                async () => await host.BrowseAsync(m_operationContext, view, []).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadViewIdUnknown));

            provider.Setup(p => p.GetMetadataAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<NodeMetadata?>((NodeMetadata?)null));
            using ContinuationPoint gone = CreateContinuationPoint(nodeClassMask: 0);
            Assert.That(
                async () => await host.BrowseAsync(m_operationContext, gone, []).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task TranslateLeavesNodesOfOtherProvidersToTheDispatcherAsync()
        {
            Mock<INodeProvider> provider = CreateProvider(
                new ProviderReference(ReferenceTypeIds.Organizes, false, s_foreignId),
                new ProviderReference(ReferenceTypeIds.Organizes, true, s_nodeId));
            IAsyncNodeManager host = Host(provider.Object);
            var targets = new List<ExpandedNodeId>();
            var unresolved = new List<NodeId>();

            await host.TranslateBrowsePathAsync(
                m_operationContext,
                new NodeHandle { NodeId = s_nodeId },
                new RelativePathElement
                {
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    TargetName = new QualifiedName("Speed", 2)
                },
                targets,
                unresolved).ConfigureAwait(false);

            // neither the remote target nor the inverse reference is followed.
            Assert.That(targets, Is.Empty);
            Assert.That(unresolved, Has.Count.EqualTo(1));
            Assert.That(unresolved[0], Is.EqualTo(s_foreignId));
        }

        /// <summary>
        /// A shutdown that is cancelled already stops the provider when nothing is in its way.
        /// </summary>
        [Test]
        public async Task CancelledShutdownStopsTheProviderAsync()
        {
            Mock<INodeProvider> provider = CreateProvider();
            provider.As<IMonitoringNodeProvider>();
            IAsyncNodeManager host = Host(provider.Object);

            await host.DeleteAddressSpaceAsync(new CancellationToken(canceled: true)).ConfigureAwait(false);

            provider.Verify(p => p.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Every call that ends the host waits for the one stop of the provider, which keeps what it
        /// needs until then.
        /// </summary>
        [Test]
        public async Task ProviderIsDisposedAfterItsOnlyStopAsync([Values] bool isMonitoring)
        {
            Mock<INodeProvider> provider = CreateProvider();
            Mock<IAsyncDisposable> disposable = provider.As<IAsyncDisposable>();
            disposable.Setup(d => d.DisposeAsync()).Returns(default(ValueTask));
            if (isMonitoring)
            {
                provider.As<IMonitoringNodeProvider>();
            }
            var stopping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.Setup(p => p.StopAsync(It.IsAny<CancellationToken>())).Returns(() =>
            {
                stopping.TrySetResult(true);
                return new ValueTask(release.Task);
            });
            IAsyncNodeManager host = Host(provider.Object);
            Task[] calls;
            try
            {
                Task deletion = host.DeleteAddressSpaceAsync().AsTask();
                await stopping.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                calls =
                [
                    deletion,
                    host.DeleteAddressSpaceAsync().AsTask(),
                    ((IAsyncDisposable)host).DisposeAsync().AsTask()
                ];
                await Task.Delay(200).ConfigureAwait(false);

                Assert.That(Array.Exists(calls, call => call.IsCompleted), Is.False);
                disposable.Verify(d => d.DisposeAsync(), Times.Never);
            }
            finally
            {
                release.SetResult(true);
            }
            await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            provider.Verify(p => p.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
            disposable.Verify(d => d.DisposeAsync(), Times.Once);
        }

        /// <summary>
        /// The disposal stops a provider that was started when nothing deleted the address space before,
        /// and disposes it also when it fails to stop.
        /// </summary>
        [Test]
        public async Task DisposalStopsAStartedProviderAsync([Values] bool isMonitoring, [Values] bool fails)
        {
            var calls = new List<string>();
            Mock<INodeProvider> provider = CreateProvider();
            provider.As<IAsyncDisposable>().Setup(d => d.DisposeAsync()).Returns(() =>
            {
                calls.Add("dispose");
                return default;
            });
            if (isMonitoring)
            {
                provider.As<IMonitoringNodeProvider>();
            }
            provider.Setup(p => p.StopAsync(It.IsAny<CancellationToken>())).Returns(() =>
            {
                calls.Add("stop");
                return fails ? throw new InvalidOperationException("The device is busy.") : default;
            });
            IAsyncNodeManager host = Host(provider.Object);
            await host.CreateAddressSpaceAsync(new ExternalReferences()).ConfigureAwait(false);

            if (fails)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(DisposeAsync).ConfigureAwait(false);
            }
            else
            {
                await DisposeAsync().ConfigureAwait(false);
            }
            // nothing stops a provider that is disposed.
            await host.DeleteAddressSpaceAsync().ConfigureAwait(false);

            Assert.That(calls, Is.EqualTo(s_stopAndDispose));

            Task DisposeAsync()
            {
                return ((IAsyncDisposable)host).DisposeAsync().AsTask();
            }
        }

        /// <summary>
        /// The provider is disposed once. Every call that disposes the host waits for that and has the
        /// same outcome.
        /// </summary>
        [Test]
        public async Task EveryDisposalIsTheOnlyOneOfTheProviderAsync([Values] bool isMonitoring, [Values] bool fails)
        {
            Mock<INodeProvider> provider = CreateProvider();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Mock<IAsyncDisposable> disposable = provider.As<IAsyncDisposable>();
            disposable.Setup(d => d.DisposeAsync()).Returns(() => new ValueTask(release.Task));
            if (isMonitoring)
            {
                provider.As<IMonitoringNodeProvider>();
            }
            var host = (IAsyncDisposable)Host(provider.Object);

            Task[] calls = [host.DisposeAsync().AsTask(), host.DisposeAsync().AsTask()];
            await Task.Delay(200).ConfigureAwait(false);
            bool isEarly = Array.Exists(calls, call => call.IsCompleted);
            if (fails)
            {
                release.SetException(new InvalidOperationException("The device is busy."));
            }
            else
            {
                release.SetResult(true);
            }

            Assert.That(isEarly, Is.False);
            foreach (Task call in new[] { calls[0], calls[1], host.DisposeAsync().AsTask() })
            {
                Task outcome = call.WaitAsync(TimeSpan.FromSeconds(30));
                if (fails)
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => outcome).ConfigureAwait(false);
                }
                else
                {
                    await outcome.ConfigureAwait(false);
                }
            }
            disposable.Verify(d => d.DisposeAsync(), Times.Once);
        }

        /// <summary>
        /// A provider that could not stop is asked again, but not after it has stopped.
        /// </summary>
        [Test]
        public async Task FailedStopOfTheProviderIsRepeatedAsync()
        {
            Mock<INodeProvider> provider = CreateProvider();
            provider.SetupSequence(p => p.StopAsync(It.IsAny<CancellationToken>()))
                .Throws(new InvalidOperationException("The device is busy."))
                .Returns(default(ValueTask));
            IAsyncNodeManager host = Host(provider.Object);

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await host.DeleteAddressSpaceAsync().ConfigureAwait(false)).ConfigureAwait(false);
            await host.DeleteAddressSpaceAsync().ConfigureAwait(false);
            await host.DeleteAddressSpaceAsync().ConfigureAwait(false);
            await ((IAsyncDisposable)host).DisposeAsync().ConfigureAwait(false);

            provider.Verify(p => p.StopAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        /// <summary>
        /// A provider can report a cancelled request with an error of its own. The request ends as
        /// cancelled, because that error says nothing about the node.
        /// </summary>
        [Test]
        public async Task CancelledRequestDoesNotFailWithTheErrorOfTheProviderAsync()
        {
            using var cancellation = new CancellationTokenSource();
            var provider = new Mock<IMonitoringNodeProvider>();
            provider.Setup(p => p.GetMetadataAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    cancellation.Cancel();
                    throw new ServiceResultException(StatusCodes.BadRequestCancelledByClient);
                });
            IAsyncNodeManager host = Host(provider.Object);
            MonitoredItemCreateOperation[] create = CreateItem(out ServiceResult[] errors);

            await Assert.CatchAsync<OperationCanceledException>(async () => await host.CreateMonitoredItemsAsync(
                m_operationContext, 7, 250, TimestampsToReturn.Server, create, false, new MonitoredItemIdFactory(),
                cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(errors[0]?.StatusCode, Is.Not.EqualTo(StatusCodes.BadRequestCancelledByClient));
        }

        [Test]
        public async Task DisposingTheHostDisposesTheProviderAsync()
        {
            Mock<INodeProvider> asyncProvider = CreateProvider();
            Mock<IAsyncDisposable> asyncDisposable = asyncProvider.As<IAsyncDisposable>();
            asyncDisposable.Setup(d => d.DisposeAsync()).Returns(default(ValueTask));
            await DisposeHostAsync(asyncProvider.Object).ConfigureAwait(false);
            asyncDisposable.Verify(d => d.DisposeAsync(), Times.Once);

            Mock<INodeProvider> syncProvider = CreateProvider();
            Mock<IDisposable> disposable = syncProvider.As<IDisposable>();
            await DisposeHostAsync(syncProvider.Object).ConfigureAwait(false);
            disposable.Verify(d => d.Dispose(), Times.Once);

            Assert.That(
                async () => await DisposeHostAsync(CreateProvider().Object).ConfigureAwait(false),
                Throws.Nothing);
        }

        [Test]
        public async Task FactoryHostsTheProviderItCreatesAsync()
        {
            INodeProvider provider = CreateProvider().Object;
            IAsyncNodeManagerFactory factory = NodeProviders.CreateFactory((context, configuration) => provider);
            Assert.That(factory.NamespacesUris.Count, Is.Zero);
            IAsyncNodeManager host = await factory.CreateAsync(m_context, new ApplicationConfiguration())
                .ConfigureAwait(false);
            Assert.That(host.NamespaceUris, Is.EqualTo(provider.NamespaceUris.ToArray()));

            IAsyncNodeManagerFactory broken = NodeProviders.CreateFactory((context, configuration) => null!);
            Assert.That(
                async () => await broken.CreateAsync(m_context, new ApplicationConfiguration())
                    .ConfigureAwait(false),
                Throws.InvalidOperationException);
            Assert.That(() => NodeProviders.CreateFactory(null!), Throws.ArgumentNullException);
            var configuration = new ApplicationConfiguration();
            Assert.That(() => NodeProviders.Host(null!, provider, configuration), Throws.ArgumentNullException);
            Assert.That(() => NodeProviders.Host(m_context, null!, configuration), Throws.ArgumentNullException);
            Assert.That(() => NodeProviders.Host(m_context, provider, null!), Throws.ArgumentNullException);
        }

        /// <summary>
        /// The namespaces of a factory route the requests to its host, so they are checked when it is
        /// created and do not change with the array of the caller.
        /// </summary>
        [Test]
        public void FactoryKeepsTheNamespacesItWasCreatedWith()
        {
            INodeProvider provider = CreateProvider().Object;
            string[] namespaceUris = ["urn:opcfoundation.org:tests:a", "urn:opcfoundation.org:tests:b"];
            string[] expected = [.. namespaceUris];
            IAsyncNodeManagerFactory factory = Create(namespaceUris);
            namespaceUris[0] = "urn:opcfoundation.org:tests:changed";
            Assert.That(factory.NamespacesUris.ToArray(), Is.EqualTo(expected));

            Assert.That(Create([]).NamespacesUris.Count, Is.Zero);
            Assert.That(() => Create(null!), Throws.ArgumentNullException);
            Assert.That(() => Create([expected[0], null!]), Throws.ArgumentException);
            Assert.That(() => Create([string.Empty]), Throws.ArgumentException);
            Assert.That(() => Create([" "]), Throws.ArgumentException);

            IAsyncNodeManagerFactory Create(string[] uris)
            {
                return NodeProviders.CreateFactory((context, configuration) => provider, uris);
            }
        }

        private static async Task DisposeHostAsync(INodeProvider provider)
        {
            var server = new Mock<IServerInternal>();
            server.SetupGet(c => c.Telemetry).Returns(NUnitTelemetryContext.Create());
            IAsyncNodeManager host = NodeProviders.Host(
                server.Object.AsNodeProviderContext(), provider, new ApplicationConfiguration());
            await ((IAsyncDisposable)host).DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// A provider that knows the node Speed only, with a reference to a node of another server.
        /// </summary>
        private static Mock<INodeProvider> CreateProvider(params ProviderReference[] references)
        {
            var provider = new Mock<INodeProvider>();
            provider.SetupGet(p => p.NamespaceUris).Returns(["urn:opcfoundation.org:tests:host"]);
            provider.Setup(p => p.GetMetadataAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()))
                .Returns((OperationContext? context, NodeHandle handle, CancellationToken ct) =>
                    new ValueTask<NodeMetadata?>(new NodeMetadata(handle, handle.NodeId)
                    {
                        BrowseName = new QualifiedName("Speed", 2)
                    }));
            provider.Setup(p => p.GetReferencesAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ArrayOf<ProviderReference>>(
                    [new ProviderReference(ReferenceTypeIds.Organizes, false, s_remoteId), .. references]));
            return provider;
        }

        private static ContinuationPoint CreateContinuationPoint(uint nodeClassMask)
        {
            return new ContinuationPoint
            {
                NodeToBrowse = new NodeHandle { NodeId = s_nodeId },
                BrowseDirection = BrowseDirection.Both,
                NodeClassMask = nodeClassMask,
                ResultMask = BrowseResultMask.All
            };
        }

        /// <summary>
        /// Hosts a provider that creates monitored items with the given action, and collects those it
        /// has to delete.
        /// </summary>
        private static (IAsyncNodeManager Host, List<IMonitoredItem> Deleted) CreateMonitoringHost(
            IMonitoredItemQueueFactory queues,
            Action<IProviderMonitoredItemFactory, MonitoredItemCreateOperation[]> create,
            Action<IProviderMonitoredItemModifier, MonitoredItemModifyOperation[]>? modify = null,
            ApplicationConfiguration? configuration = null,
            double? minimumSamplingInterval = null)
        {
            var server = new Mock<IServerInternal>();
            server.Setup(s => s.Telemetry).Returns(NUnitTelemetryContext.Create());
            server.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
            server.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));
            server.Setup(s => s.MonitoredItemQueueFactory).Returns(queues);
            var deleted = new List<IMonitoredItem>();
            var provider = new Mock<IMonitoringNodeProvider>();
            SetupMetadata(provider, NodeClass.Variable);
            provider.Setup(p => p.CreateMonitoredItemsAsync(
                It.IsAny<OperationContext>(), It.IsAny<IProviderMonitoredItemFactory>(),
                It.IsAny<ReadOnlyMemory<MonitoredItemCreateOperation>>(), It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, IProviderMonitoredItemFactory items,
                    ReadOnlyMemory<MonitoredItemCreateOperation> operations, CancellationToken _) =>
                {
                    create(items, operations.ToArray());
                    // the mock keeps the arguments of its calls.
                    provider.Invocations.Clear();
                    return default;
                });
            provider.Setup(p => p.ReadAsync(
                It.IsAny<OperationContext>(), It.IsAny<double>(), It.IsAny<ReadOnlyMemory<ReadOperation>>(),
                It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, double _, ReadOnlyMemory<ReadOperation> operations,
                    CancellationToken _) =>
                {
                    foreach (ReadOperation operation in operations.Span)
                    {
                        Assert.That(
                            operation.Request.AttributeId, Is.EqualTo(Attributes.MinimumSamplingInterval));
                        if (minimumSamplingInterval is { } minimum)
                        {
                            operation.SetResult(new DataValue(Variant.From(minimum)));
                        }
                    }
                    return default;
                });
            provider.Setup(p => p.ModifyMonitoredItemsAsync(
                It.IsAny<OperationContext>(), It.IsAny<IProviderMonitoredItemModifier>(),
                It.IsAny<ReadOnlyMemory<MonitoredItemModifyOperation>>(), It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, IProviderMonitoredItemModifier items,
                    ReadOnlyMemory<MonitoredItemModifyOperation> operations, CancellationToken _) =>
                {
                    modify?.Invoke(items, operations.ToArray());
                    return default;
                });
            provider.Setup(p => p.DeleteMonitoredItemsAsync(
                It.IsAny<OperationContext>(), It.IsAny<ReadOnlyMemory<MonitoredItemOperation>>(),
                It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, ReadOnlyMemory<MonitoredItemOperation> operations, CancellationToken _) =>
                {
                    foreach (MonitoredItemOperation operation in operations.Span)
                    {
                        deleted.Add(operation.MonitoredItem);
                    }
                    return default;
                });
            return (
                NodeProviders.Host(
                    server.Object.AsNodeProviderContext(),
                    provider.Object,
                    configuration ?? new ApplicationConfiguration()),
                deleted);
        }

        /// <summary>
        /// Lets every node of a provider have the given node class, or none of them exist.
        /// </summary>
        private static void SetupMetadata(Mock<IMonitoringNodeProvider> provider, NodeClass? nodeClass)
        {
            provider.Setup(p => p.GetMetadataAsync(
                It.IsAny<OperationContext?>(), It.IsAny<NodeHandle>(), It.IsAny<CancellationToken>()))
                .Returns((OperationContext? _, NodeHandle handle, CancellationToken _) =>
                    new ValueTask<NodeMetadata?>(nodeClass == null
                        ? null
                        : new NodeMetadata(handle, handle.NodeId) { NodeClass = nodeClass.Value }));
        }

        private static MonitoredItemCreateOperation[] CreateItem(out ServiceResult[] errors)
        {
            return CreateItems(1, out errors);
        }

        private static MonitoredItemCreateOperation[] CreateItems(int count, out ServiceResult[] errors)
        {
            return CreateItems(CreateRequests(count), out errors);
        }

        private static MonitoredItemCreateRequest[] CreateRequests(int count)
        {
            return [.. Enumerable.Range(0, count).Select(
                _ => new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = s_nodeId, AttributeId = Attributes.Value }
                })];
        }

        private static MonitoredItemCreateOperation[] CreateItems(
            MonitoredItemCreateRequest[] requests, out ServiceResult[] errors)
        {
            return NodeManagerOperations.CreateMonitoredItemCreate(
                requests,
                Array.ConvertAll(requests, _ => new NodeHandle { NodeId = s_nodeId }),
                out _,
                out _,
                out errors);
        }

        private static MonitoredItemModifyOperation[] ModifyItem(out ServiceResult[] errors)
        {
            return NodeManagerOperations.CreateMonitoredItemModify(
                [new MonitoredItemModifyRequest()], [Mock.Of<IMonitoredItem>()], out _, out errors);
        }

        private static MonitoredItemOperation[] Items(out ServiceResult[] errors)
        {
            return NodeManagerOperations.CreateMonitoredItem([Mock.Of<IMonitoredItem>()], out errors);
        }
    }
}
