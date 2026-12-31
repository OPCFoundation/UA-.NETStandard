// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.Tests
{
    [TestFixture]
    [Category("XRegistry")]
    public sealed class XRegistryAsyncNodeManagerTests
    {
        [TestCase("registration")]
        [TestCase("fast-path")]
#if !XREGISTRY_PROBE_EXCLUDES_FEDERATION
        [TestCase("federation")]
#endif
        public void CancelledStartupPublishesNoNodes(string managerKind)
        {
            var options = new XRegistryServerOptions();
            using AsyncCustomNodeManager manager = CreateManager(managerKind, options);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            Assert.That(
                async () => await manager.CreateAddressSpaceAsync(
                    new Dictionary<NodeId, IList<IReference>>(),
                    cancellation.Token).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(
                manager.Find(ExpandedNodeId.ToNodeId(
                    ObjectTypeIds.RegistryType,
                    manager.SystemContext.NamespaceUris)),
                Is.Null);
        }

        [TestCase("registration")]
        [TestCase("fast-path")]
#if !XREGISTRY_PROBE_EXCLUDES_FEDERATION
        [TestCase("federation")]
#endif
        public async Task InterruptedRecursiveStartupRollsBackPublishedNodes(string managerKind)
        {
            var options = new XRegistryServerOptions();
            IServerInternal server = XRegistryServerTestHarness.CreateServer(options.RegistryNamespaceUri).Object;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool interrupt = true;
            RegistryState? partialRegistry = null;
            using AsyncCustomNodeManager manager = managerKind switch
            {
                "registration" => new InterceptedRegistrationNodeManager(server, options, BeforeAdd),
                "fast-path" => new InterceptedFastPathNodeManager(server, options, BeforeAdd),
#if !XREGISTRY_PROBE_EXCLUDES_FEDERATION
                "federation" => new InterceptedFederationNodeManager(server, options, BeforeAdd),
#endif
                _ => throw new ArgumentOutOfRangeException(nameof(managerKind))
            };
            var existingReference = new NodeStateReference(
                ReferenceTypeIds.HasNotifier, false, new NodeId("another-registry", 1));
            var externalReferences = new Dictionary<NodeId, IList<IReference>>
            {
                [Ua.ObjectIds.Server] = [existingReference]
            };
            using var cancellation = new CancellationTokenSource();
            Task startup = manager.CreateAddressSpaceAsync(externalReferences, cancellation.Token).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            NodeId registryTypeId = ExpandedNodeId.ToNodeId(
                ObjectTypeIds.RegistryType, manager.SystemContext.NamespaceUris);
            Assert.That(manager.Find(registryTypeId), Is.Not.Null);
            cancellation.Cancel();
            Assert.That(() => startup, Throws.InstanceOf<OperationCanceledException>());
            Assert.Multiple(() =>
            {
                Assert.That(manager.Find(registryTypeId), Is.Null);
                Assert.That(externalReferences, Has.Count.EqualTo(1));
                Assert.That(externalReferences[Ua.ObjectIds.Server], Has.Count.EqualTo(1));
                Assert.That(externalReferences[Ua.ObjectIds.Server][0], Is.SameAs(existingReference));
                if (partialRegistry is not null)
                {
                    Assert.That(manager.Find(partialRegistry.NodeId), Is.Null);
                }
            });
            if (partialRegistry is not null)
            {
                Assert.That(
                    async () => await partialRegistry.GetOrCreateGroup!.OnCall!(
                        new NodeCallbackContext(manager.SystemContext), partialRegistry.GetOrCreateGroup, partialRegistry.NodeId,
                        "not-initialized").ConfigureAwait(false),
                    Throws.TypeOf<ServiceResultException>());
            }

            interrupt = false;
            await manager.CreateAddressSpaceAsync(externalReferences).ConfigureAwait(false);
            Assert.That(manager.Find(registryTypeId), Is.Not.Null);
            if (manager is XRegistryRegistrationNodeManager registration)
            {
                Assert.That(RegistryOf(registration), Is.Not.Null);
            }

            async ValueTask<NodeState> BeforeAdd(NodeState node, CancellationToken ct)
            {
                // the registration manager is interrupted while it registers the registry
                // root (a configure step), the others once their model is indexed.
                bool shouldInterrupt = managerKind == "registration"
                    ? node is BaseInstanceState { Parent: RegistryState }
                    : node is BaseObjectTypeState { BrowseName.Name: "RegistryType" };
                if (interrupt && shouldInterrupt)
                {
                    partialRegistry = (node as BaseInstanceState)?.Parent as RegistryState;
                    entered.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                }
                return node;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DeletionNotificationsCanReenterTheRegistry(bool attributeDeletion)
        {
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(new InMemoryResourceStore())
                .ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            RegistryState registry = RegistryOf(manager);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            bool notified = false;
            NodeState target = resource;
            if (attributeDeletion)
            {
                await manager.OnAddAttributeAsync(resource.Labels!, resource.Epoch, "to-delete", "value", 0)
                    .ConfigureAwait(false);
                target = resource.Labels!.FindChild(manager.SystemContext,
                    new QualifiedName("to-delete", resource.NodeId.NamespaceIndex))!;
            }
            target.OnStateChangedAsync = async (context, node, changes, ct) =>
            {
                if ((changes & NodeStateChangeMasks.Deleted) != 0)
                {
                    GetOrCreateGroupMethodStateResult result = await registry.GetOrCreateGroup!.OnCall!(
                        new NodeCallbackContext(manager.SystemContext, timeout.Token), registry.GetOrCreateGroup, registry.NodeId, "schemas")
                        .ConfigureAwait(false);
                    Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
                    notified = true;
                }
            };

            ServiceResult result;
            if (attributeDeletion)
            {
                RemoveAttributeMethodStateResult deleted = await manager.OnRemoveAttributeAsync(
                    resource.Labels!, resource.Epoch, "to-delete", 0, cancellationToken: timeout.Token)
                    .ConfigureAwait(false);
                result = deleted.ServiceResult;
            }
            else
            {
                DeleteMethodStateResult deleted = await manager.OnDeleteResourceAsync(resource, 0, timeout.Token)
                    .ConfigureAwait(false);
                result = deleted.ServiceResult;
            }

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result), Is.True);
                Assert.That(notified, Is.True);
                Assert.That(manager.Find(target.NodeId), Is.Null);
            });
        }

        [Test]
        public async Task RetiringFastPathCannotDeleteItsReentrantReplacement()
        {
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(new InMemoryResourceStore())
                .ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            var contentId = new NodeId(ByteString.From([1, 2, 3, 4]), resource.NodeId.NamespaceIndex);
            NodeState previous = manager.Find(contentId)!;
            ResourceState? replacement = null;
            previous.OnStateChangedAsync = async (context, node, changes, ct) =>
            {
                if ((changes & NodeStateChangeMasks.Deleted) != 0)
                {
                    replacement = await CreateCommittedResourceAsync(manager, "replacement").ConfigureAwait(false);
                }
            };

            DeleteMethodStateResult deleted = await manager.OnDeleteResourceAsync(resource, 0)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(deleted.ServiceResult), Is.True);
                Assert.That(replacement, Is.Not.Null);
                Assert.That(manager.Find(contentId), Is.Not.Null.And.Not.SameAs(previous));
                Assert.That(manager.Find(resource.NodeId), Is.Null);
            });
            await manager.OnDeleteResourceAsync(replacement!, 0).ConfigureAwait(false);
            Assert.That(manager.Find(contentId), Is.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RetiringResourceCannotAllocateAnotherHandle(bool writing)
        {
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(new InMemoryResourceStore())
                .ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            NodeState fastPath = manager.Find(new NodeId(
                ByteString.From([1, 2, 3, 4]), resource.NodeId.NamespaceIndex))!;
            OpenMethodStateResult opened = new();
            AddAttributeMethodStateResult attribute = new();
            bool notified = false;
            AttributesState labels = resource.Labels!;
            fastPath.OnStateChangedAsync = async (context, node, changes, ct) =>
            {
                if ((changes & NodeStateChangeMasks.Deleted) != 0)
                {
                    opened = await resource.Open!.OnCall!(
                        new NodeCallbackContext(manager.SystemContext), resource.Open, resource.NodeId, writing ? (byte)2 : (byte)1).ConfigureAwait(false);
                    attribute = await labels.AddAttribute!.OnCall!(
                        new NodeCallbackContext(manager.SystemContext), labels.AddAttribute, labels.NodeId, "late", "value", 0).ConfigureAwait(false);
                    notified = true;
                }
            };

            await manager.OnDeleteResourceAsync(resource, 0).ConfigureAwait(false);

            Assert.That(notified, Is.True);
            Assert.That(opened.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            Assert.That(opened.FileHandle, Is.Zero);
            Assert.That(attribute.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            ResourceState replacement = await CreateCommittedResourceAsync(manager, "replacement")
                .ConfigureAwait(false);
            Assert.That(manager.Find(replacement.NodeId), Is.SameAs(replacement));
        }

        [TestCase("fast-path")]
        [TestCase("resource")]
        [TestCase("child")]
        public async Task FailingDeletionNotificationDoesNotAbandonCommittedCleanup(string failureTarget)
        {
            var contents = new InMemoryResourceStore();
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(contents)
                .ConfigureAwait(false);
            ResourceState first = await CreateCommittedResourceAsync(manager, "a").ConfigureAwait(false);
            ResourceState second = await CreateCommittedResourceAsync(manager, "b", ByteString.From([5, 6, 7, 8]))
                .ConfigureAwait(false);
            GroupState group = GroupOf(first);
            var originalNodes = new List<NodeState>();
            CollectNodes(group, manager.SystemContext, originalNodes);
            NodeState fastPath = manager.Find(new NodeId(
                ByteString.From([1, 2, 3, 4]), first.NodeId.NamespaceIndex))!;
            originalNodes.Add(fastPath);
            originalNodes.Add(manager.Find(new NodeId(
                ByteString.From([5, 6, 7, 8]), second.NodeId.NamespaceIndex))!);
            NodeState failure = failureTarget switch
            {
                "resource" => first,
                "child" => first.OpenCount!,
                _ => fastPath
            };
            failure.OnStateChangedAsync = (_, _, changes, _) =>
                (changes & NodeStateChangeMasks.Deleted) == 0
                    ? default
                    : throw new InvalidOperationException("Injected deletion notification failure.");

            Assert.That(
                async () => await manager.OnDeleteGroupAsync(group, 0).ConfigureAwait(false),
                Throws.InvalidOperationException.With.Message.EqualTo("Injected deletion notification failure."));

            foreach (NodeState node in originalNodes)
            {
                Assert.That(manager.Find(node.NodeId), Is.Null, $"Node {node.NodeId} was left behind.");
            }
            Assert.That(
                (await contents.ReadAsync(first.NodeId.ToString(), 0, 8).ConfigureAwait(false)).IsNull, Is.True);
            Assert.That(
                (await contents.ReadAsync(second.NodeId.ToString(), 0, 8).ConfigureAwait(false)).IsNull, Is.True);
            Assert.That(GroupChildren(manager), Does.Not.Contain(group));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedStoreDeletionIsRetainedForRetry(bool deleteGroup)
        {
            var contents = new InMemoryResourceStore();
            Mock<IXRegistryResourceStore> store = CreateStore(contents);
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(store.Object)
                .ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            string storeKey = resource.NodeId.ToString();
            GroupState group = GroupOf(resource);
            bool fail = true;
            store.Setup(s => s.DeleteAsync(storeKey, It.IsAny<CancellationToken>()))
                .Returns((string key, CancellationToken ct) => fail
                    ? throw new IOException("Injected store deletion failure.")
                    : contents.DeleteAsync(key, ct));

            Assert.That(
                () => deleteGroup
                    ? manager.OnDeleteGroupAsync(group, 0).AsTask()
                    : manager.OnDeleteResourceAsync(resource, 0).AsTask(),
                Throws.TypeOf<IOException>().With.Message.EqualTo("Injected store deletion failure."));
            Assert.That(manager.Find(resource.NodeId), Is.Null);
            Assert.That((await contents.ReadAsync(storeKey, 0, 4).ConfigureAwait(false)).IsNull, Is.False);

            fail = false;
            uint epoch = RegistryOf(manager).Epoch!.Value;
            DeleteMethodStateResult retried = deleteGroup
                ? await manager.OnDeleteGroupAsync(group, 0).ConfigureAwait(false)
                : await manager.OnDeleteResourceAsync(resource, 0).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(retried.ServiceResult), Is.True);
            Assert.That((await contents.ReadAsync(storeKey, 0, 4).ConfigureAwait(false)).IsNull, Is.True);
            Assert.That(RegistryOf(manager).Epoch!.Value, Is.EqualTo(epoch));
        }

        [TestCase("open")]
        [TestCase("create")]
        [TestCase("close")]
        public async Task RetainedCleanupFailureCannotInterruptAnotherUpload(string operation)
        {
            var contents = new InMemoryResourceStore();
            Mock<IXRegistryResourceStore> store = CreateStore(contents);
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(store.Object)
                .ConfigureAwait(false);
            ResourceState deleted = await CreateCommittedResourceAsync(manager, "a").ConfigureAwait(false);
            ResourceState target = await CreateCommittedResourceAsync(manager, "b", ByteString.From([5, 6, 7, 8]))
                .ConfigureAwait(false);
            GroupState group = GroupOf(target);
            uint handle = 0;
            if (operation == "close")
            {
                OpenMethodStateResult opened = await target.Open!.OnCall!(
                    new NodeCallbackContext(manager.SystemContext), target.Open, target.NodeId, 2).ConfigureAwait(false);
                handle = opened.FileHandle;
                await target.Write!.OnCall!(
                    new NodeCallbackContext(manager.SystemContext), target.Write, target.NodeId, handle, ByteString.From([9, 9])).ConfigureAwait(false);
            }
            string deletedKey = deleted.NodeId.ToString();
            bool fail = true;
            store.Setup(s => s.DeleteAsync(deletedKey, It.IsAny<CancellationToken>()))
                .Returns((string key, CancellationToken ct) => fail
                    ? throw new IOException("Injected retained cleanup failure.")
                    : contents.DeleteAsync(key, ct));
            Assert.That(
                async () => await manager.OnDeleteResourceAsync(deleted, 0).ConfigureAwait(false),
                Throws.TypeOf<IOException>());

            if (operation == "create")
            {
                CreateResourceMethodStateResult created = await group.CreateResource!.OnCall!(
                    new NodeCallbackContext(manager.SystemContext), group.CreateResource, group.NodeId, "c", "v1", true).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(created.ServiceResult), Is.True);
                target = (ResourceState)manager.Find(created.ResourceNodeId)!;
                handle = created.FileHandle;
            }
            else if (operation == "open")
            {
                OpenMethodStateResult opened = await target.Open!.OnCall!(
                    new NodeCallbackContext(manager.SystemContext), target.Open, target.NodeId, 2).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(opened.ServiceResult), Is.True);
                handle = opened.FileHandle;
            }
            if (operation != "close")
            {
                await target.Write!.OnCall!(
                    new NodeCallbackContext(manager.SystemContext), target.Write, target.NodeId, handle, ByteString.From([9, 9])).ConfigureAwait(false);
            }
            CloseMethodStateResult closed = await target.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), target.Close, target.NodeId, handle)
                .ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True);
            ByteString bytes = await contents.ReadAsync(target.NodeId.ToString(), 0, 8).ConfigureAwait(false);
            Assert.That(bytes, Is.EqualTo(operation == "create"
                ? ByteString.From([9, 9])
                : ByteString.From([9, 9, 7, 8])));

            fail = false;
            await manager.OnDeleteResourceAsync(deleted, 0).ConfigureAwait(false);
            Assert.That((await contents.ReadAsync(deletedKey, 0, 8).ConfigureAwait(false)).IsNull, Is.True);
            OpenMethodStateResult reopened = await target.Open!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), target.Open, target.NodeId, 2).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(reopened.ServiceResult), Is.True);
        }

        [Test]
        public async Task MultipleDeletionFailuresAreReportedAfterAllNodesAreRemoved()
        {
            var contents = new InMemoryResourceStore();
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(contents)
                .ConfigureAwait(false);
            ResourceState first = await CreateCommittedResourceAsync(manager, "a").ConfigureAwait(false);
            ResourceState second = await CreateCommittedResourceAsync(manager, "b", ByteString.From([5, 6, 7, 8]))
                .ConfigureAwait(false);
            GroupState group = GroupOf(first);
            NodeState firstFastPath = manager.Find(new NodeId(
                ByteString.From([1, 2, 3, 4]), first.NodeId.NamespaceIndex))!;
            NodeState secondFastPath = manager.Find(new NodeId(
                ByteString.From([5, 6, 7, 8]), second.NodeId.NamespaceIndex))!;
            firstFastPath.OnStateChangedAsync = (_, _, _, _) =>
                throw new InvalidOperationException("First sink failed.");
            secondFastPath.OnStateChangedAsync = (_, _, _, _) =>
                throw new InvalidOperationException("Second sink failed.");

            Assert.That(
                async () => await manager.OnDeleteGroupAsync(group, 0).ConfigureAwait(false),
                Throws.TypeOf<AggregateException>().With.Property("InnerExceptions").Count.EqualTo(2));
            Assert.Multiple(() =>
            {
                Assert.That(manager.Find(first.NodeId), Is.Null);
                Assert.That(manager.Find(second.NodeId), Is.Null);
                Assert.That(manager.Find(group.NodeId), Is.Null);
                Assert.That(manager.Find(firstFastPath.NodeId), Is.Null);
                Assert.That(manager.Find(secondFastPath.NodeId), Is.Null);
            });
            Assert.That(
                (await contents.ReadAsync(first.NodeId.ToString(), 0, 4).ConfigureAwait(false)).IsNull, Is.True);
            Assert.That(
                (await contents.ReadAsync(second.NodeId.ToString(), 0, 4).ConfigureAwait(false)).IsNull, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedHandleNotificationReleasesTheUndisclosedReservation(bool duringCreation)
        {
            NodeState? changedNode = null;
            Func<NodeState, CancellationToken, ValueTask<NodeState>>? beforeAdd = null;
            if (duringCreation)
            {
                beforeAdd = (node, _) =>
                {
                    if (node is ResourceState { Parent: ResourceVersionsState { Parent: ResourceState logical } }
                        version &&
                        logical.BrowseName.Name == "undisclosed")
                    {
                        InjectNotificationFailure(version.OpenCount!);
                    }
                    return new ValueTask<NodeState>(node);
                };
            }
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(
                new InMemoryResourceStore(), beforeAdd: beforeAdd).ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            GroupState group = GroupOf(resource);
            if (!duringCreation)
            {
                InjectNotificationFailure(resource.OpenCount!);
            }

            if (duringCreation)
            {
                Assert.That(
                    async () => await group.CreateResource!.OnCall!(
                        new NodeCallbackContext(manager.SystemContext), group.CreateResource, group.NodeId,
                        "undisclosed", "v1", true).ConfigureAwait(false),
                    Throws.InvalidOperationException.With.Message.EqualTo("Injected notification failure."));
            }
            else
            {
                Assert.That(
                    async () => await resource.Open!.OnCall!(
                        new NodeCallbackContext(manager.SystemContext), resource.Open, resource.NodeId, 2)
                        .ConfigureAwait(false),
                    Throws.InvalidOperationException.With.Message.EqualTo("Injected notification failure."));
            }
            Assert.That(changedNode, Is.Not.Null);
            changedNode!.OnStateChangedAsync = null;

            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Open, resource.NodeId, 2).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(opened.ServiceResult), Is.True);
            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Close, resource.NodeId, opened.FileHandle)
                .ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True);
            Assert.That(resource.OpenCount!.Value, Is.Zero);

            void InjectNotificationFailure(NodeState node)
            {
                changedNode = node;
                node.OnStateChangedAsync = (_, _, _, _) =>
                    throw new InvalidOperationException("Injected notification failure.");
            }
        }

        [Test]
        public async Task CancelledBaselineReadReleasesTheWriterReservation()
        {
            var contents = new InMemoryResourceStore();
            Mock<IXRegistryResourceStore> store = CreateStore(contents);
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(store.Object)
                .ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Setup(s => s.ReadAsync(
                    It.IsAny<string>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(async (string key, long offset, int count, CancellationToken ct) =>
                {
                    entered.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    return ByteString.Empty;
                });
            using var cancellation = new CancellationTokenSource();
            Task<OpenMethodStateResult> opening = resource.Open!.OnCall!(
                new NodeCallbackContext(manager.SystemContext, cancellation.Token), resource.Open, resource.NodeId, 2).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            cancellation.Cancel();

            Assert.That(() => opening,
                Throws.InstanceOf<OperationCanceledException>());
            store.Setup(s => s.ReadAsync(
                    It.IsAny<string>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((string key, long offset, int count, CancellationToken ct) =>
                    contents.ReadAsync(key, offset, count, ct));

            OpenMethodStateResult reopened = await resource.Open.OnCall(
                new NodeCallbackContext(manager.SystemContext), resource.Open, resource.NodeId, 2)
                .ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(reopened.ServiceResult), Is.True);
            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Close, resource.NodeId, reopened.FileHandle)
                .ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True);
            Assert.That(resource.OpenCount!.Value, Is.Zero);
        }

        [Test]
        public async Task CancelledReadDoesNotConsumeItsReservedRange()
        {
            var contents = new InMemoryResourceStore();
            Mock<IXRegistryResourceStore> store = CreateStore(contents);
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(store.Object)
                .ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Open, resource.NodeId, 1)
                .ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Setup(s => s.ReadAsync(
                    It.IsAny<string>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(async (string key, long offset, int count, CancellationToken ct) =>
                {
                    entered.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    return ByteString.Empty;
                });
            using var cancellation = new CancellationTokenSource();
            Task<ReadMethodStateResult> reading = resource.Read!.OnCall!(
                new NodeCallbackContext(manager.SystemContext, cancellation.Token), resource.Read, resource.NodeId, opened.FileHandle, 2)
                .AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            cancellation.Cancel();
            Assert.That(() => reading,
                Throws.InstanceOf<OperationCanceledException>());

            store.Setup(s => s.ReadAsync(
                    It.IsAny<string>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((string key, long offset, int count, CancellationToken ct) =>
                    contents.ReadAsync(key, offset, count, ct));
            ReadMethodStateResult retried = await resource.Read.OnCall(
                new NodeCallbackContext(manager.SystemContext), resource.Read, resource.NodeId, opened.FileHandle, 2)
                .ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(retried.ServiceResult), Is.True);
            Assert.That(retried.Data, Is.EqualTo(ByteString.From([1, 2])));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task TeardownDrainsCloseAndPreservesTheInjectedStore(bool synchronousDispose)
        {
            var contents = new InMemoryResourceStore();
            Mock<IXRegistryResourceStore> store = CreateStore(contents);
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(store.Object)
                .ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Open, resource.NodeId, 2)
                .ConfigureAwait(false);
            await resource.Write!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Write, resource.NodeId, opened.FileHandle,
                ByteString.From([5, 6])).ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            store.As<IXRegistryAtomicResourceStore>().Setup(s => s.ReplaceAsync(
                    It.IsAny<string>(), It.IsAny<ByteString>(), It.IsAny<CancellationToken>()))
                .Returns(async (string key, ByteString data, CancellationToken ct) =>
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                    await contents.ReplaceAsync(key, data, ct).ConfigureAwait(false);
                });
            Task<CloseMethodStateResult> closing = resource.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Close, resource.NodeId, opened.FileHandle)
                .AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Task teardown;
            if (synchronousDispose)
            {
                manager.Dispose();
                teardown = Task.CompletedTask;
            }
            else
            {
                teardown = manager.DeleteAddressSpaceAsync().AsTask();
            }
            try
            {
                Assert.That(closing.IsCompleted, Is.False);
                Assert.That(teardown.IsCompleted, Is.EqualTo(synchronousDispose));
            }
            finally
            {
                release.TrySetResult(true);
            }
            CloseMethodStateResult closed = await closing.ConfigureAwait(false);
            await teardown.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            ByteString persisted = await store.Object.ReadAsync(resource.NodeId.ToString(), 0, 4)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True);
                Assert.That(manager.Find(resource.NodeId), Is.Null);
                Assert.That(persisted, Is.EqualTo(ByteString.From([5, 6, 3, 4])));
            });
        }

        [Test]
        public async Task StartupAwaitsAnAsynchronousModelLoader()
        {
            var options = new XRegistryServerOptions();
            using var manager = new DelayedRegistrationNodeManager(
                XRegistryServerTestHarness.CreateServer(options.RegistryNamespaceUri).Object,
                options);
            Task startup = manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).AsTask();
            await manager.LoadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            try
            {
                Assert.That(startup.IsCompleted, Is.False);
                Assert.That(manager.Find(new NodeId(
                    XRegistryWellKnown.RegistryObject,
                    manager.SystemContext.NamespaceUris.GetIndexOrAppend(options.RegistryNamespaceUri))), Is.Null);
            }
            finally
            {
                manager.ReleaseLoad.TrySetResult(true);
            }
            await startup.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(RegistryOf(manager), Is.Not.Null);
        }

        [Test]
        public async Task CancellingAQueuedMutationLeavesTheGraphUnchanged()
        {
            var options = new XRegistryServerOptions();
            using var manager = new DelayedRegistrationNodeManager(
                XRegistryServerTestHarness.CreateServer(options.RegistryNamespaceUri).Object,
                options);
            manager.ReleaseLoad.TrySetResult(true);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                .ConfigureAwait(false);
            RegistryState registry = RegistryOf(manager);
            Task<CreateGroupMethodStateResult> first = registry.CreateGroup!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), registry.CreateGroup, registry.NodeId, "held")
                .AsTask();
            await manager.GroupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            using var cancellation = new CancellationTokenSource();
            Task<CreateGroupMethodStateResult> queued = registry.CreateGroup.OnCall(
                new NodeCallbackContext(manager.SystemContext, cancellation.Token), registry.CreateGroup, registry.NodeId, "cancelled")
                .AsTask();
            try
            {
                Assert.That(queued.IsCompleted, Is.False);
                cancellation.Cancel();
                Assert.That(() => queued, Throws.InstanceOf<OperationCanceledException>());
            }
            finally
            {
                manager.ReleaseGroup.TrySetResult(true);
            }
            CreateGroupMethodStateResult completed = await first.ConfigureAwait(false);
            List<BaseInstanceState> children = GroupChildren(manager);
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(completed.ServiceResult), Is.True);
                Assert.That(children, Does.Contain(manager.Find(completed.GroupNodeId)));
                Assert.That(children.Exists(node => node is GroupState group &&
                    group.BrowseName.Name == "cancelled"), Is.False);
            });
        }

        [Test]
        public async Task SessionClosingRefreshesOpenCountWithoutClosingOtherSessions()
        {
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(new InMemoryResourceStore())
                .ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            var firstContext = new Mock<ISystemContext>();
            var firstSessionId = new NodeId("first-session", 1);
            firstContext.As<ISessionSystemContext>().Setup(c => c.SessionId).Returns(firstSessionId);
            var secondContext = new Mock<ISystemContext>();
            secondContext.As<ISessionSystemContext>().Setup(c => c.SessionId).Returns(new NodeId("second-session", 1));
            OpenMethodStateResult first = await resource.Open!.OnCall!(
                new NodeCallbackContext(firstContext.Object), resource.Open, resource.NodeId, 1).ConfigureAwait(false);
            OpenMethodStateResult second = await resource.Open.OnCall(
                new NodeCallbackContext(secondContext.Object), resource.Open, resource.NodeId, 1).ConfigureAwait(false);
            Assert.That(resource.OpenCount!.Value, Is.EqualTo(2));

            await manager.SessionClosingAsync(null!, firstSessionId, deleteSubscriptions: true)
                .ConfigureAwait(false);
            ReadMethodStateResult stillOpen = await resource.Read!.OnCall!(
                new NodeCallbackContext(secondContext.Object), resource.Read, resource.NodeId, second.FileHandle, 4)
                .ConfigureAwait(false);
            ReadMethodStateResult removed = await resource.Read.OnCall(
                new NodeCallbackContext(firstContext.Object), resource.Read, resource.NodeId, first.FileHandle, 4)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(resource.OpenCount.Value, Is.EqualTo(1));
                Assert.That(ServiceResult.IsGood(stillOpen.ServiceResult), Is.True);
                Assert.That(stillOpen.Data, Is.EqualTo(ByteString.From([1, 2, 3, 4])));
                Assert.That(removed.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
            });
        }

        [Test]
        public async Task FilePropertiesAwaitAsynchronousChangeNotifications()
        {
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(new InMemoryResourceStore())
                .ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            var observed = new List<ushort>();
            resource.OpenCount!.OnStateChangedAsync = async (context, node, changes, ct) =>
            {
                await Task.Yield();
                observed.Add(resource.OpenCount.Value);
            };

            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Open, resource.NodeId, 1)
                .ConfigureAwait(false);
            Assert.That(observed, Has.Count.EqualTo(1));
            await resource.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Close, resource.NodeId, opened.FileHandle)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(observed, Has.Count.EqualTo(2));
                Assert.That(observed[0], Is.EqualTo(1));
                Assert.That(observed[1], Is.Zero);
            });
        }

        [Test]
        public async Task CommittingDocumentReservesTheLastVersionEpochAndRejectsOverflowAsync()
        {
            var contents = new InMemoryResourceStore();
            Mock<IXRegistryResourceStore> store = CreateStore(contents);
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(
                store.Object, eventsEnabled: true).ConfigureAwait(false);
            ResourceState version = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            var context = new NodeCallbackContext(manager.SystemContext);
            AttributesState labels = version.Labels!;
            AddAttributeMethodStateResult added = await labels.AddAttribute!.OnCall!(
                context, labels.AddAttribute, labels.NodeId, "owner", "first", 0).ConfigureAwait(false);
            Assert.That(added.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            version.Epoch!.Value = uint.MaxValue - 1;
            int reports = 0;
            RegistryOf(manager).OnReportEvent = (_, _, _) => reports++;
            int replacements = 0;
            store.As<IXRegistryAtomicResourceStore>().Setup(s => s.ReplaceAsync(
                    It.IsAny<string>(), It.IsAny<ByteString>(), It.IsAny<CancellationToken>()))
                .Returns(async (string key, ByteString data, CancellationToken ct) =>
                {
                    replacements++;
                    // The store runs outside the manager gate. Neither label operation can claim
                    // the revision already needed by this Close.
                    AddAttributeMethodStateResult update = await labels.AddAttribute.OnCall!(
                        context, labels.AddAttribute, labels.NodeId, "owner", "second", 0).ConfigureAwait(false);
                    RemoveAttributeMethodStateResult removal = await labels.RemoveAttribute!.OnCall!(
                        context, labels.RemoveAttribute, labels.NodeId, "owner", 0).ConfigureAwait(false);
                    Assert.That(update.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                    Assert.That(removal.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                    Assert.That(version.Epoch.Value, Is.EqualTo(uint.MaxValue - 1));
                    Assert.That(reports, Is.Zero);
                    await contents.ReplaceAsync(key, data, ct).ConfigureAwait(false);
                });
            OpenMethodStateResult writer = await version.Open!.OnCall!(
                context, version.Open, version.NodeId, 6).ConfigureAwait(false);
            var document = ByteString.From(8, 9);
            WriteMethodStateResult written = await version.Write!.OnCall!(
                context, version.Write, version.NodeId, writer.FileHandle, document).ConfigureAwait(false);
            Assert.That(written.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            CloseMethodStateResult committed = await version.Close!.OnCall!(
                context, version.Close, version.NodeId, writer.FileHandle).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(committed.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(version.Epoch.Value, Is.EqualTo(uint.MaxValue));
            Assert.That(reports, Is.EqualTo(2));
            DateTimeUtc modified = version.ModifiedAt!.Value;
            reports = 0;

            OpenMethodStateResult erase = await version.Open.OnCall!(
                context, version.Open, version.NodeId, 6).ConfigureAwait(false);
            Assert.That(erase.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            CloseMethodStateResult exhausted = await version.Close.OnCall!(
                context, version.Close, version.NodeId, erase.FileHandle).ConfigureAwait(false);
            Assert.That(exhausted.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            OpenMethodStateResult clean = await version.Open.OnCall!(
                context, version.Open, version.NodeId, 2).ConfigureAwait(false);
            Assert.That(clean.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            CloseMethodStateResult released = await version.Close.OnCall!(
                context, version.Close, version.NodeId, clean.FileHandle).ConfigureAwait(false);
            Assert.That(released.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(version.Epoch.Value, Is.EqualTo(uint.MaxValue));
            Assert.That(version.ModifiedAt.Value, Is.EqualTo(modified));
            Assert.That(version.OpenCount!.Value, Is.Zero);
            Assert.That(reports, Is.Zero);
            Assert.That(replacements, Is.EqualTo(1));
            Assert.That(await contents.ReadAsync(version.NodeId.ToString(), 0, 8).ConfigureAwait(false),
                Is.EqualTo(document));
        }

        [Test]
        public async Task DirtyCloseKeepsFileExclusiveUntilNotificationCompletes()
        {
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(
                new InMemoryResourceStore(), eventsEnabled: true).ConfigureAwait(false);
            ResourceState resource = await CreateCommittedResourceAsync(manager).ConfigureAwait(false);
            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Open, resource.NodeId, 6)
                .ConfigureAwait(false);
            await resource.Write!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Write, resource.NodeId, opened.FileHandle,
                ByteString.From([9, 8])).ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reports = 0;
            RegistryOf(manager).OnReportEventAsync = async (context, node, evt, ct) =>
            {
                if (Interlocked.Increment(ref reports) == 1)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }
            };

            Task<CloseMethodStateResult> closing = resource.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Close, resource.NodeId, opened.FileHandle).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            try
            {
                OpenMethodStateResult reader = await resource.Open.OnCall!(
                    new NodeCallbackContext(manager.SystemContext), resource.Open, resource.NodeId, 1)
                    .ConfigureAwait(false);
                OpenMethodStateResult writer = await resource.Open.OnCall!(
                    new NodeCallbackContext(manager.SystemContext), resource.Open, resource.NodeId, 6)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(reader.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadNotReadable));
                    Assert.That(writer.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadNotWritable));
                });
            }
            finally
            {
                release.TrySetResult(true);
                await closing.ConfigureAwait(false);
            }
        }

        [Test]
        public async Task AwaitingAnEventSinkDoesNotHoldTheMutationGate()
        {
            using XRegistryRegistrationNodeManager manager = await CreateRegistrationAsync(
                new InMemoryResourceStore(), eventsEnabled: true).ConfigureAwait(false);
            RegistryState registry = RegistryOf(manager);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reports = 0;
            registry.OnReportEventAsync = async (context, node, evt, ct) =>
            {
                if (Interlocked.Increment(ref reports) == 1)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }
            };
            Task<CreateGroupMethodStateResult> first = registry.CreateGroup!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), registry.CreateGroup, registry.NodeId, "first")
                .AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            try
            {
                Assert.That(first.IsCompleted, Is.False);
                CreateGroupMethodStateResult second = await registry.CreateGroup.OnCall(
                    new NodeCallbackContext(manager.SystemContext), registry.CreateGroup, registry.NodeId, "second")
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(second.ServiceResult), Is.True);
                Assert.That(manager.Find(second.GroupNodeId), Is.Not.Null);
            }
            finally
            {
                release.TrySetResult(true);
            }
            CreateGroupMethodStateResult completed = await first.ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(completed.ServiceResult), Is.True);
            Assert.That(manager.Find(completed.GroupNodeId), Is.Not.Null);
        }

        private static async Task<XRegistryRegistrationNodeManager> CreateRegistrationAsync(
            IXRegistryResourceStore store,
            bool eventsEnabled = false,
            Func<NodeState, CancellationToken, ValueTask<NodeState>>? beforeAdd = null)
        {
            var options = new XRegistryServerOptions
            {
                ResourceStore = store,
                ContentIdProvider = new XRegistryServerTestHarness.FakeContentIdProvider(),
                MaxConcurrentUploads = 1,
                EventsEnabled = eventsEnabled,
                EventSourceUrl = "https://registry.example.test"
            };
            IServerInternal server = XRegistryServerTestHarness.CreateServer(options.RegistryNamespaceUri).Object;
            RegistrationTestOwner manager = beforeAdd is null
                ? new RegistrationTestOwner(server.AsNodeProviderContext(), null!, options)
                : new InterceptedRegistrationNodeManager(server, options, beforeAdd);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                .ConfigureAwait(false);
            return manager;
        }

        private static async Task<ResourceState> CreateCommittedResourceAsync(
            XRegistryRegistrationNodeManager manager,
            string resourceId = "document",
            ByteString document = default)
        {
            RegistryState registry = RegistryOf(manager);
            GetOrCreateGroupMethodStateResult createdGroup = await registry.GetOrCreateGroup!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), registry.GetOrCreateGroup, registry.NodeId, "schemas")
                .ConfigureAwait(false);
            var group = (GroupState)manager.Find(createdGroup.GroupNodeId)!;
            CreateResourceMethodStateResult created = await group.CreateResource!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), group.CreateResource, group.NodeId, resourceId, "v1", true).ConfigureAwait(false);
            var resource = (ResourceState)manager.Find(created.ResourceNodeId)!;
            WriteMethodStateResult written = await resource.Write!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Write, resource.NodeId, created.FileHandle,
                document.IsNull ? ByteString.From([1, 2, 3, 4]) : document)
                .ConfigureAwait(false);
            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), resource.Close, resource.NodeId, created.FileHandle).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(written.ServiceResult), Is.True);
                Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True);
            });
            return resource;
        }

        private static void CollectNodes(NodeState node, ISystemContext context, List<NodeState> nodes)
        {
            nodes.Add(node);
            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                CollectNodes(child, context, nodes);
            }
        }

        private static GroupState GroupOf(ResourceState version)
        {
            Assert.That(version.Parent, Is.TypeOf<ResourceVersionsState>());
            var versions = (ResourceVersionsState)version.Parent!;
            Assert.That(versions.Parent, Is.TypeOf<ResourceState>());
            var logical = (ResourceState)versions.Parent!;
            Assert.That(logical.Parent, Is.TypeOf<ResourceCollectionState>());
            var collection = (ResourceCollectionState)logical.Parent!;
            Assert.That(collection.CollectionName!.Value, Is.EqualTo("resources"));
            Assert.That(logical.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
            Assert.That(collection.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
            Assert.That(collection.Parent, Is.TypeOf<GroupState>());
            return (GroupState)collection.Parent!;
        }

        private static RegistryState RegistryOf(XRegistryRegistrationNodeManager manager)
        {
            return (RegistryState)manager.Find(new NodeId(
                XRegistryWellKnown.RegistryObject,
                manager.SystemContext.NamespaceUris.GetIndexOrAppend(
                    XRegistryWellKnown.XRegistryNamespaceUri)))!;
        }

        private static List<BaseInstanceState> GroupChildren(XRegistryRegistrationNodeManager manager)
        {
            var children = new List<BaseInstanceState>();
            RegistryOf(manager).GetChildren(manager.SystemContext, children);
            var groups = (GroupCollectionState)children.Find(static child => child is GroupCollectionState)!;
            Assert.That(groups, Is.Not.Null);
            children.Clear();
            groups.GetChildren(manager.SystemContext, children);
            return children;
        }

        private static Mock<IXRegistryResourceStore> CreateStore(InMemoryResourceStore contents)
        {
            var store = new Mock<IXRegistryResourceStore>(MockBehavior.Strict);
            store.As<IXRegistryAtomicResourceStore>()
                .Setup(s => s.ReplaceAsync(
                    It.IsAny<string>(), It.IsAny<ByteString>(), It.IsAny<CancellationToken>()))
                .Returns((string key, ByteString document, CancellationToken ct) =>
                    contents.ReplaceAsync(key, document, ct));
            store.Setup(s => s.ReadAsync(
                    It.IsAny<string>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((string key, long offset, int count, CancellationToken ct) =>
                    contents.ReadAsync(key, offset, count, ct));
            store.Setup(s => s.WriteAsync(
                    It.IsAny<string>(), It.IsAny<long>(), It.IsAny<ByteString>(), It.IsAny<CancellationToken>()))
                .Returns((string key, long offset, ByteString data, CancellationToken ct) =>
                    contents.WriteAsync(key, offset, data, ct));
            store.Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string key, CancellationToken ct) => contents.DeleteAsync(key, ct));
            store.Setup(s => s.GetLengthAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string key, CancellationToken ct) => contents.GetLengthAsync(key, ct));
            return store;
        }

        private static AsyncCustomNodeManager CreateManager(
            string managerKind,
            XRegistryServerOptions options)
        {
            INodeProviderContext context = XRegistryServerTestHarness
                .CreateServer(options.RegistryNamespaceUri).Object.AsNodeProviderContext();
            return managerKind switch
            {
                "registration" => new RegistrationTestOwner(context, null!, options),
                "fast-path" => new XRegistryFastPathNodeManager(context, null!, options),
#if !XREGISTRY_PROBE_EXCLUDES_FEDERATION
                "federation" => new XRegistryFederationNodeManager(context, null!, options),
#endif
                _ => throw new ArgumentOutOfRangeException(nameof(managerKind))
            };
        }

        /// <summary>
        /// Calls <paramref name="beforeAdd"/> for every object and variable instance before it
        /// is indexed, and for the RegistryType once the model is indexed (in a configure step
        /// after the manager's own).
        /// </summary>
        private static void Intercept(
            AddressSpaceDefinitionBuilder definition,
            Func<NodeState, CancellationToken, ValueTask<NodeState>> beforeAdd)
        {
            definition
                .OnInstanceOf<BaseInstanceState>(
                    Ua.ObjectTypeIds.BaseObjectType,
                    async (context, node) => await beforeAdd(node, context.CancellationToken)
                        .ConfigureAwait(false))
                .OnInstanceOf<BaseInstanceState>(
                    VariableTypeIds.BaseVariableType,
                    async (context, node) => await beforeAdd(node, context.CancellationToken)
                        .ConfigureAwait(false))
                .Configure(async (activation, ct) =>
                {
                    NodeState? registryType = activation.Editor.Find(ExpandedNodeId.ToNodeId(
                        ObjectTypeIds.RegistryType, activation.SystemContext.NamespaceUris));
                    if (registryType is not null)
                    {
                        await beforeAdd(registryType, ct).ConfigureAwait(false);
                    }
                });
        }

        private sealed class InterceptedRegistrationNodeManager(
            IServerInternal server,
            XRegistryServerOptions options,
            Func<NodeState, CancellationToken, ValueTask<NodeState>> beforeAdd)
            : RegistrationTestOwner(server.AsNodeProviderContext(), null!, options)
        {
            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                Intercept(definition, beforeAdd);
            }
        }

        private sealed class InterceptedFastPathNodeManager(
            IServerInternal server,
            XRegistryServerOptions options,
            Func<NodeState, CancellationToken, ValueTask<NodeState>> beforeAdd)
            : XRegistryFastPathNodeManager(server.AsNodeProviderContext(), null!, options)
        {
            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                Intercept(definition, beforeAdd);
            }
        }

#if !XREGISTRY_PROBE_EXCLUDES_FEDERATION
        private sealed class InterceptedFederationNodeManager(
            IServerInternal server,
            XRegistryServerOptions options,
            Func<NodeState, CancellationToken, ValueTask<NodeState>> beforeAdd)
            : XRegistryFederationNodeManager(server.AsNodeProviderContext(), null!, options)
        {
            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                Intercept(definition, beforeAdd);
            }
        }
#endif

        private sealed class DelayedRegistrationNodeManager(
            IServerInternal server,
            XRegistryServerOptions options) : RegistrationTestOwner(server.AsNodeProviderContext(), null!, options)
        {
            public TaskCompletionSource<bool> LoadEntered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> ReleaseLoad { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> GroupEntered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> ReleaseGroup { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                definition
                    .AddNodes(async (context, cancellationToken) =>
                    {
                        LoadEntered.TrySetResult(true);
                        await ReleaseLoad.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                            .ConfigureAwait(false);
                        return new NodeStateCollection();
                    })
                    .OnInstanceOf<BaseInstanceState>(
                        Ua.ObjectTypeIds.BaseObjectType,
                        async (context, node) =>
                        {
                            if (node is GroupState group && group.BrowseName.Name == "held")
                            {
                                GroupEntered.TrySetResult(true);
                                await ReleaseGroup.Task.WaitAsync(
                                    TimeSpan.FromSeconds(10),
                                    context.CancellationToken).ConfigureAwait(false);
                            }
                        });
            }
        }
    }
}
