// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Tests of the definition members that replace an override of the node manager: node
    /// management, historians, transferred items and the release of resources.
    /// </summary>
    public sealed partial class AddressSpaceDefinitionTests
    {
        private static readonly string[] s_releaseOrder = ["second", "first"];
        private static readonly string[] s_readyOrder = ["first", "second", "second"];

        [Test]
        public void HooksRejectNullAndAFrozenDefinition()
        {
            var builder = new AddressSpaceDefinitionBuilder();
            Assert.That(() => builder.UseHistorian((Func<NodeState, IHistorianProvider?>)null!), Throws.ArgumentNullException);
            Assert.That(() => builder.ValidateMonitoringFilter(null!), Throws.ArgumentNullException);
            Assert.That(() => builder.OnDispose(null!), Throws.ArgumentNullException);
            Assert.That(() => builder.OnDeactivating(null!), Throws.ArgumentNullException);
            Assert.That(() => builder.OnServerReady(null!), Throws.ArgumentNullException);

            builder.Build();
            Assert.That(() => builder.AllowNodeManagement(), Throws.InvalidOperationException);
            Assert.That(() => builder.OnDispose(() => default), Throws.InvalidOperationException);
            Assert.That(() => builder.OnDeactivating(() => default), Throws.InvalidOperationException);
            Assert.That(() => builder.OnServerReady((_, _) => default), Throws.InvalidOperationException);
        }

        [Test]
        public void NodeManagementIsAllowedByTheDefinition()
        {
            using Harness closed = CreateHarness();
            using Harness open = CreateHarness(definition => definition.AllowNodeManagement());

            Assert.That(closed.Manager.AllowNodeManagement, Is.False);
            Assert.That(open.Manager.AllowNodeManagement, Is.True);
        }

        [Test]
        public void HistorianIsSelectedPerNodeWhenItIsNeeded()
        {
            IHistorianProvider? late = null;
            var own = new BaseDataVariableState(null) { NodeId = new NodeId("Own", 1) };
            var other = new BaseDataVariableState(null) { NodeId = new NodeId("Other", 1) };
            using Harness h = CreateHarness(definition => definition
                .UseHistorian(node => node.NodeId == own.NodeId ? late : null));

            Assert.That(h.Manager.HistorianOf(own), Is.Null);
            late = new Mock<IHistorianProvider>().Object;
            Assert.That(h.Manager.HistorianOf(own), Is.SameAs(late));
            Assert.That(h.Manager.HistorianOf(other), Is.Null);
            Assert.That(h.Manager.Definition.Historian, Is.Null);

            // the last registration counts.
            AddressSpaceDefinition single = new AddressSpaceDefinitionBuilder()
                .UseHistorian(_ => null).UseHistorian(late).Build();
            Assert.That(single.Historian, Is.SameAs(late));
            Assert.That(single.HistorianSelector!(own), Is.SameAs(late));
        }

        [Test]
        public async Task ObserverSeesTransferredItemsAsync()
        {
            var observer = new TransferObserver();
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context => [CreateTree(context, 0)])
                .Observe(observer));
            await h.ActivateAsync().ConfigureAwait(false);
            Mock<IMonitoredItem> own = CreateItem(h.Namespace);
            Mock<IMonitoredItem> foreign = CreateItem((ushort)(h.Namespace + 5));
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.TransferSubscriptions, RequestLifetime.None);

            await TransferAsync(foreign.Object).ConfigureAwait(false);
            Assert.That(observer.Transferred, Is.Empty);
            await TransferAsync(own.Object, foreign.Object).ConfigureAwait(false);
            Assert.That(observer.Transferred, Is.EqualTo(new[] { own.Object }));

            // a caller that commits the transfer later says when.
            observer.Transferred.Clear();
            var deferred = new MonitoredItemTransferOptions { Committed = [] };
            await TransferWithAsync(deferred, own.Object).ConfigureAwait(false);
            Assert.That(observer.Transferred, Is.Empty);
            await deferred.NotifyCommittedAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(observer.Transferred, Is.EqualTo(new[] { own.Object }));

            // meanwhile an item can be deleted, or belong to another session again.
            observer.Transferred.Clear();
            Mock<IMonitoredItem> removed = CreateItem(h.Namespace);
            Mock<IMonitoredItem> disposed = CreateItem(h.Namespace);
            Mock<IMonitoredItem> moved = CreateItem(h.Namespace);
            var session = new Mock<ISession>();
            session.SetupGet(s => s.Id).Returns(new NodeId(1234));
            deferred = new MonitoredItemTransferOptions { Committed = [] };
            await TransferWithAsync(deferred, removed.Object, disposed.Object, moved.Object, own.Object)
                .ConfigureAwait(false);
            removed.As<IMonitoredItemGenerationBinding>().SetupGet(b => b.IsRemoved).Returns(true);
            disposed.As<IMonitoredItemGenerationBinding>().SetupGet(b => b.IsDisposed).Returns(true);
            moved.SetupGet(i => i.Session).Returns(session.Object);
            await deferred.NotifyCommittedAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(observer.Transferred, Is.EqualTo(new[] { own.Object }));

            Task TransferAsync(params IMonitoredItem[] items)
            {
                return TransferWithAsync(new MonitoredItemTransferOptions(), items);
            }

            async Task TransferWithAsync(MonitoredItemTransferOptions options, params IMonitoredItem[] items)
            {
                MonitoredItemOperation[] operations = NodeManagerOperations.CreateMonitoredItem(items, out _);
                await h.Manager.TransferMonitoredItemsAsync(context, false, operations, options)
                    .ConfigureAwait(false);
            }

            static Mock<IMonitoredItem> CreateItem(ushort namespaceIndex)
            {
                var item = new Mock<IMonitoredItem>();
                item.As<IMonitoredItemGenerationBinding>();
                item.SetupGet(i => i.ManagerHandle)
                    .Returns(new NodeHandle { NodeId = new NodeId("Root.A.Leaf", namespaceIndex) });
                return item;
            }
        }

        [Test]
        public async Task ReleaseStepsRunInReverseOrderAfterTheNodesAreReleasedAsync()
        {
            var released = new List<string>();
            int nodes = -1;
            using Harness h = CreateHarness();
            h.Define = definition => definition
                .AddNodes(context => [CreateTree(context, 0)])
                .OnDispose(() =>
                {
                    released.Add("first");
                    return default;
                })
                .OnDispose(() =>
                {
                    released.Add("second");
                    nodes = h.Manager.PredefinedNodes.Count;
                    throw new InvalidOperationException("The device is gone.");
                });
            await h.ActivateAsync().ConfigureAwait(false);

            AggregateException? failure = await Assert.ThrowsAsync<AggregateException>(
                async () => await h.Manager.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(failure!.InnerExceptions, Has.Exactly(1).TypeOf<InvalidOperationException>());
            Assert.That(released, Is.EqualTo(s_releaseOrder));
            Assert.That(nodes, Is.Zero);
        }

        /// <summary>
        /// The deletion of the address space stops what the manager runs while its nodes exist,
        /// and the disposal that follows does not stop it again.
        /// </summary>
        [Test]
        public async Task DeactivatingStepsRunOnceBeforeTheNodesAreReleasedAsync()
        {
            var stopped = new List<string>();
            var nodes = new List<int>();
            using Harness h = CreateHarness();
            h.Define = definition => definition
                .AddNodes(context => [CreateTree(context, 0)])
                .OnDeactivating(() => StopAsync("first"))
                .OnDeactivating(() => StopAsync("second"));
            await h.ActivateAsync().ConfigureAwait(false);
            int activated = h.Manager.PredefinedNodes.Count;
            Assert.That(stopped, Is.Empty);

            await h.Manager.DeleteAddressSpaceAsync().ConfigureAwait(false);

            Assert.That(stopped, Is.EqualTo(s_releaseOrder));
            Assert.That(activated, Is.Not.Zero);
            Assert.That(nodes, Is.EqualTo(new[] { activated, activated }));
            Assert.That(h.Manager.PredefinedNodes, Has.Count.Zero);
            await h.Manager.DisposeAsync().ConfigureAwait(false);
            Assert.That(stopped, Has.Count.EqualTo(2));

            async ValueTask StopAsync(string name)
            {
                await Task.Yield();
                stopped.Add(name);
                nodes.Add(h.Manager.PredefinedNodes.Count);
            }
        }

        /// <summary>
        /// A manager that is disposed without the deletion of its address space stops first: the
        /// drain of the disposal waits for operations that only end once they are stopped.
        /// </summary>
        [Test]
        public async Task DisposalRunsTheDeactivatingStepsBeforeItWaitsForOperationsAsync()
        {
            var running = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NodeState? found = null;
            using Harness h = CreateHarness();
            h.Define = definition => definition
                .AddNodes(context => [CreateTree(context, 0)])
                .OnDeactivating(async () =>
                {
                    found = h.Manager.Find(new NodeId("Root", h.Namespace));
                    await h.Manager.RunAsync(() => default).ConfigureAwait(false);
                    running.SetResult(true);
                });
            await h.ActivateAsync().ConfigureAwait(false);
            Task operation = h.Manager.RunAsync(() => new ValueTask(running.Task)).AsTask();

            await h.Manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            Assert.That(found, Is.Not.Null);
            await operation.ConfigureAwait(false);
        }

        /// <summary>
        /// The disposal of an idle manager waits for an operation that a deactivating step starts and
        /// does not wait for. What the step left behind cannot begin another one after that.
        /// </summary>
        [Test]
        public async Task DisposalWaitsForWhatADeactivatingStepStartedAsync()
        {
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int nodes = -1;
            Task operation = Task.CompletedTask;
            Task late = Task.CompletedTask;
            Exception? failure = null;
            using Harness h = CreateHarness();
            h.Define = definition => definition
                .AddNodes(context => [CreateTree(context, 0)])
                .OnDeactivating(() =>
                {
                    operation = h.Manager.RunAsync(async () =>
                    {
                        await release.Task.ConfigureAwait(false);
                        nodes = h.Manager.PredefinedNodes.Count;
                    }).AsTask();
                    late = RunLateAsync();
                    return default;
                })
                .OnDispose(async () =>
                {
                    released.SetResult(true);
                    try
                    {
                        await late.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException exception)
                    {
                        failure = exception;
                    }
                });
            await h.ActivateAsync().ConfigureAwait(false);

            Task disposal = h.Manager.DisposeAsync().AsTask();
            await Task.WhenAny(disposal, Task.Delay(300)).ConfigureAwait(false);
            bool isDisposedEarly = disposal.IsCompleted || released.Task.IsCompleted;
            release.SetResult(true);
            await Task.WhenAll(operation, disposal).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            Assert.That(isDisposedEarly, Is.False);
            Assert.That(nodes, Is.Positive);
            Assert.That(failure, Is.Not.Null);

            async Task RunLateAsync()
            {
                await released.Task.ConfigureAwait(false);
                await h.Manager.RunAsync(() => default).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// What a configure step started is stopped before the rollback removes the nodes.
        /// </summary>
        [Test]
        public async Task FailedActivationRunsTheDeactivatingStepsAsync()
        {
            var nodes = new List<int>();
            using Harness h = CreateHarness();
            h.Define = definition => definition
                .AddNodes(context => [CreateTree(context, 0)])
                .Configure((_, _) => throw new InvalidOperationException("The device is gone."))
                .OnDeactivating(() =>
                {
                    nodes.Add(h.Manager.PredefinedNodes.Count);
                    throw new NotSupportedException("Nothing runs.");
                });

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await h.ActivateAsync().ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(nodes, Has.Count.EqualTo(1));
            Assert.That(nodes[0], Is.Not.Zero);
            Assert.That(h.Manager.PredefinedNodes, Has.Count.Zero);
            await h.Manager.DisposeAsync().ConfigureAwait(false);
            Assert.That(nodes, Has.Count.EqualTo(1));
        }

        /// <summary>
        /// An activated step is part of the activation: when it fails, the host gets no reference
        /// to the nodes, which are removed.
        /// </summary>
        [Test]
        public async Task FailedActivatedStepRollsTheActivationBackAsync([Values] bool fails)
        {
            int nodes = 0;
            int stopped = 0;
            var references = new Dictionary<NodeId, IList<IReference>>();
            using Harness h = CreateHarness();
            h.Define = definition => definition
                .AddNodes(context =>
                {
                    BaseObjectState root = CreateTree(context, 0);
                    root.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                    return [root];
                })
                .OnActivated((_, _) =>
                {
                    nodes = h.Manager.PredefinedNodes.Count;
                    Assert.That(references, Is.Empty);
                    return fails ? throw new InvalidOperationException("The device is gone.") : default;
                })
                .OnDeactivating(() =>
                {
                    stopped++;
                    return default;
                });

            Task activation = h.Manager.CreateAddressSpaceAsync(references).AsTask();

            if (fails)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await activation.ConfigureAwait(false)).ConfigureAwait(false);
            }
            else
            {
                await activation.ConfigureAwait(false);
            }
            Assert.That(nodes, Is.Not.Zero);
            Assert.That(references, fails ? Is.Empty : Does.ContainKey(ObjectIds.ObjectsFolder));
            Assert.That(h.Manager.PredefinedNodes, Has.Count.EqualTo(fails ? 0 : nodes));
            Assert.That(stopped, Is.EqualTo(fails ? 1 : 0));
            await h.Manager.DisposeAsync().ConfigureAwait(false);
            Assert.That(stopped, Is.EqualTo(1));
        }

        /// <summary>
        /// Other managers get no reference before the last activated step succeeded: a step can add
        /// one, take one back that the definition staged, and a later step can still fail.
        /// </summary>
        [Test]
        public async Task ActivatedStepsStageTheReferencesToOtherManagersAsync([Values] bool fails)
        {
            var references = new Dictionary<NodeId, IList<IReference>>();
            using Harness h = CreateHarness();
            var root = new NodeId("Root", h.Namespace);
            var kept = new NodeId("Kept", h.Namespace);
            var late = new NodeId("Late", h.Namespace);
            h.Master
                .Setup(m => m.GetManagerHandleAsync(ObjectIds.ObjectsFolder, It.IsAny<CancellationToken>()))
                .Returns((NodeId id, CancellationToken _) => new ValueTask<(NodeHandle?, IAsyncNodeManager?)>(
                    (new NodeHandle { NodeId = id }, new Mock<IAsyncNodeManager>().Object)));
            h.Define = definition => definition
                .AddNodes(context =>
                {
                    BaseObjectState tree = CreateTree(context, 0);
                    tree.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                    return [tree, CreateObject(context, "Kept", 0, ObjectTypeIds.BaseObjectType)];
                })
                .OnActivated(async (_, ct) =>
                {
                    IAddressSpaceEditor editor = h.Manager.AddressSpace;
                    Assert.That(await editor.RemoveNodeAsync(root, ct).ConfigureAwait(false), Is.True);
                    await editor.AddReferenceAsync(
                        ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, kept, ct).ConfigureAwait(false);
                    await editor.AddNodeAsync(
                        CreateObject(h.Context, "Late", 0, ObjectTypeIds.BaseObjectType),
                        new AddNodeOptions
                        {
                            ParentId = ObjectIds.ObjectsFolder,
                            ReferenceTypeId = ReferenceTypeIds.Organizes
                        },
                        ct).ConfigureAwait(false);
                    Assert.That(references, Is.Empty);
                })
                .OnActivated((_, _) => fails ? throw new InvalidOperationException("The device is gone.") : default);

            Task activation = h.Manager.CreateAddressSpaceAsync(references).AsTask();

            if (fails)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await activation.ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(references, Is.Empty);
            }
            else
            {
                await activation.ConfigureAwait(false);
                Assert.That(
                    references[ObjectIds.ObjectsFolder].Select(reference => reference.TargetId),
                    Is.EquivalentTo(new ExpandedNodeId[] { kept, late }));
            }
            h.Master.Verify(
                m => m.AddReferencesAsync(
                    It.IsAny<NodeId>(), It.IsAny<IList<IReference>>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task FailingDeactivatingStepKeepsNeitherStepsNorNodesAsync()
        {
            bool stopped = false;
            using Harness h = CreateHarness();
            h.Define = definition => definition
                .AddNodes(context => [CreateTree(context, 0)])
                .OnDeactivating(() =>
                {
                    stopped = true;
                    return default;
                })
                .OnDeactivating(() => throw new NotSupportedException("The device is gone."));
            await h.ActivateAsync().ConfigureAwait(false);

            await Assert.ThrowsAsync<NotSupportedException>(
                async () => await h.Manager.DeleteAddressSpaceAsync().ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(stopped, Is.True);
            Assert.That(h.Manager.PredefinedNodes, Has.Count.Zero);

            // the host repeats a failed deletion.
            await h.Manager.DeleteAddressSpaceAsync().ConfigureAwait(false);
            await h.Manager.DisposeAsync().ConfigureAwait(false);
        }

        [Test]
        public async Task ConcurrentReleaseWaitsForTheDeactivatingStepsAsync()
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int runs = 0;
            int nodes = 0;
            using Harness h = CreateHarness();
            h.Define = definition => definition
                .AddNodes(context => [CreateTree(context, 0)])
                .OnDeactivating(async () =>
                {
                    runs++;
                    entered.SetResult(true);
                    await release.Task.ConfigureAwait(false);
                    // the step belongs to the deletion, and can use the manager that is disposed meanwhile.
                    await h.Manager.RunAsync(() =>
                    {
                        nodes = h.Manager.PredefinedNodes.Count;
                        return default;
                    }).ConfigureAwait(false);
                });
            await h.ActivateAsync().ConfigureAwait(false);

            Task delete = h.Manager.DeleteAddressSpaceAsync().AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            Task dispose = h.Manager.DisposeAsync().AsTask();
            Assert.That(dispose.IsCompleted, Is.False);
            Assert.That(h.Manager.PredefinedNodes, Has.Count.Not.Zero);
            release.SetResult(true);
            await Task.WhenAll(delete, dispose).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            Assert.That(runs, Is.EqualTo(1));
            Assert.That(nodes, Is.Not.Zero);
        }

        [Test]
        public async Task ManagerThatWasNeverActivatedHasNothingToStopAsync()
        {
            bool stopped = false;
            using Harness h = CreateHarness(definition => definition.OnDeactivating(() =>
            {
                stopped = true;
                return default;
            }));
            Assert.That(h.Manager.Definition.DeactivatingSteps, Has.Count.EqualTo(1));

            await h.Manager.DeleteAddressSpaceAsync().ConfigureAwait(false);
            await h.Manager.DisposeAsync().ConfigureAwait(false);

            Assert.That(stopped, Is.False);
        }

        [Test]
        public async Task ServerReadyStepsContinueWithTheStepThatFailedAsync()
        {
            var ready = new List<string>();
            using Harness plain = CreateHarness();
            using Harness h = CreateHarness();
            h.Define = definition => definition
                .OnServerReady((activation, _) =>
                {
                    Assert.That(activation.NodeManager, Is.SameAs(h.Manager));
                    ready.Add("first");
                    return default;
                })
                .OnServerReady((_, _) =>
                {
                    ready.Add("second");
                    return ready.Count == 2 ? throw new InvalidOperationException("Not yet.") : default;
                });
            Assert.That(NodeManagerReadiness.IsParticipant(plain.Manager), Is.False);
            Assert.That(NodeManagerReadiness.IsParticipant(h.Manager), Is.True);
            await h.ActivateAsync().ConfigureAwait(false);
            Assert.That(ready, Is.Empty);

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await h.Manager.RunServerReadyStepsAsync().ConfigureAwait(false)).ConfigureAwait(false);
            await h.Manager.RunServerReadyStepsAsync().ConfigureAwait(false);
            await h.Manager.RunServerReadyStepsAsync().ConfigureAwait(false);

            Assert.That(ready, Is.EqualTo(s_readyOrder));
        }

        [Test]
        public async Task DisposingAnUnusedManagerDoesNotBuildItsDefinitionAsync()
        {
            bool defined = false;
            using Harness h = CreateHarness(_ => defined = true);

            await h.Manager.DisposeAsync().ConfigureAwait(false);

            Assert.That(defined, Is.False);
        }

        private sealed partial class DefinitionTestNodeManager
        {
            public IHistorianProvider? HistorianOf(NodeState node)
            {
                return GetHistorianProvider(node);
            }

            /// <summary>
            /// Runs an operation that keeps the resources of the manager until it ends.
            /// </summary>
            public async ValueTask RunAsync(Func<ValueTask> operation)
            {
                await ExecuteNodeManagerOperationAsync(async _ =>
                {
                    await operation().ConfigureAwait(false);
                    return true;
                }).ConfigureAwait(false);
            }
        }

        private sealed class TransferObserver : NodeManagerObserver
        {
            public List<IMonitoredItem> Transferred { get; } = [];

            public override ValueTask OnMonitoredItemsTransferredAsync(
                ServerSystemContext context,
                ArrayOf<IMonitoredItem> monitoredItems,
                CancellationToken cancellationToken)
            {
                Transferred.AddRange(monitoredItems.ToArray()!);
                return default;
            }
        }
    }
}
