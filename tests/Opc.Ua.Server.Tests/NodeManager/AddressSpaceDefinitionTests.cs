// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: test code; the harness owns and disposes the managers it creates.
#pragma warning disable CA2000

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Tests of the declarative address space build: the immutable
    /// <see cref="AddressSpaceDefinition"/>, its one-step activation, the
    /// <c>OnInstanceOf</c> / <c>OnNode</c> hooks and the
    /// <see cref="IAddressSpaceEditor"/>.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Parallelizable(ParallelScope.All)]
    public sealed partial class AddressSpaceDefinitionTests
    {
        private const string TestNamespaceUri = "http://test.org/UA/AddressSpaceDefinition/";

        private static readonly string[] s_treeIds = ["Root", "Root.A", "Root.A.Leaf", "Root.B"];
        private static readonly string[] s_activationOrder = ["instance", "configure", "node", "activated"];
        private static readonly string[] s_exactTypeOnly = ["Base"];
        private static readonly string[] s_remainingIds = ["Root", "Root.B"];
        private static readonly string[] s_removedIds = ["Root.A", "Root.A.Leaf"];
        private static readonly string[] s_remainingChildren = ["B"];

        [Test]
        public void DefinitionIsBuiltOnceAndFrozen()
        {
            using Harness h = CreateHarness(definition => definition.AddNodes(_ => []));

            AddressSpaceDefinition first = h.Manager.Definition;

            Assert.That(h.Manager.Definition, Is.SameAs(first));
            Assert.That(first.NodeSources, Has.Count.EqualTo(1));
            Assert.That(first.NamespaceUris, Is.EqualTo(new[] { TestNamespaceUri }));

            var builder = new AddressSpaceDefinitionBuilder();
            builder.Build();
            Assert.That(() => builder.Build(), Throws.InvalidOperationException);
            Assert.That(() => builder.AddNodes(_ => []), Throws.InvalidOperationException);
        }

        [Test]
        public async Task ActivationYieldsTheSameAddressSpaceAsRuntimeRegistrationAsync()
        {
            using Harness built = CreateHarness(
                definition => definition.AddNodes(context => [CreateTree(context, 0)]));
            await built.ActivateAsync().ConfigureAwait(false);

            using Harness edited = CreateHarness();
            await edited.ActivateAsync().ConfigureAwait(false);
            await edited.Manager.AddressSpace
                .AddNodeAsync(CreateTree(edited.Context, edited.Namespace))
                .ConfigureAwait(false);

            string[] builtIds = Ids(built.Manager);
            Assert.That(builtIds, Is.EquivalentTo(Ids(edited.Manager)));
            Assert.That(builtIds, Is.EquivalentTo(s_treeIds));

            var root = (BaseObjectState)built.Manager.AddressSpace.Find(new NodeId("Root", built.Namespace))!;
            NodeState leaf = built.Manager.AddressSpace.Find(new NodeId("Root.A.Leaf", built.Namespace))!;
            Assert.That(((BaseInstanceState)((BaseInstanceState)leaf).Parent!).Parent, Is.SameAs(root));
        }

        [Test]
        public async Task ActivationRunsStepsAndHooksInOrderAsync()
        {
            var order = new List<string>();
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context => [CreateTree(context, 0)])
                .OnActivated((_, _) =>
                {
                    order.Add("activated");
                    return default;
                })
                .OnNode<BaseObjectState>(
                    new ExpandedNodeId("Root", TestNamespaceUri),
                    (_, _) => order.Add("node"))
                .OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    (context, _) => order.Add(context.IsActivation ? "instance" : "instance-runtime"),
                    includeSubtypes: false)
                .Configure((activation, _) =>
                {
                    Assert.That(activation.Editor.Find(new NodeId("Root", activation.NamespaceIndexes[0])), Is.Not.Null,
                        "Configure steps run against the indexed source nodes");
                    order.Add("configure");
                    return default;
                }));

            await h.ActivateAsync().ConfigureAwait(false);

            Assert.That(order, Is.EqualTo(s_activationOrder));
        }

        [Test]
        public async Task OnInstanceOfMatchesSubtypesAtActivationAndRuntimeAsync()
        {
            var seen = new List<(string Name, bool Activation)>();
            using Harness h = CreateHarness();
            NodeId baseType = new("BaseMachineType", h.Namespace);
            NodeId subType = new("SubMachineType", h.Namespace);
            h.Types.AddSubtype(baseType, ObjectTypeIds.BaseObjectType);
            h.Types.AddSubtype(subType, baseType);
            h.Define = definition => definition
                .AddNodes(context =>
                [
                    CreateObject(context, "BuiltBase", h.Namespace, baseType),
                    CreateObject(context, "BuiltSub", h.Namespace, subType),
                    CreateObject(context, "Unrelated", h.Namespace, ObjectTypeIds.FolderType)
                ])
                .OnInstanceOf<BaseObjectState>(
                    baseType,
                    (context, node) => seen.Add((node.BrowseName.Name!, context.IsActivation)));

            await h.ActivateAsync().ConfigureAwait(false);
            await h.Manager.AddressSpace
                .AddNodeAsync(CreateObject(h.Context, "RuntimeSub", h.Namespace, subType))
                .ConfigureAwait(false);
            h.Manager.AddressSpace.AddNode(CreateObject(h.Context, "SyncSub", h.Namespace, subType));

            Assert.That(seen, Is.EquivalentTo(new[]
            {
                ("BuiltBase", true),
                ("BuiltSub", true),
                ("RuntimeSub", false),
                ("SyncSub", false)
            }));
        }

        [Test]
        public async Task OnInstanceOfWithoutSubtypesMatchesExactTypeOnlyAsync()
        {
            var seen = new List<string>();
            using Harness h = CreateHarness();
            NodeId baseType = new("BaseMachineType", h.Namespace);
            NodeId subType = new("SubMachineType", h.Namespace);
            h.Types.AddSubtype(baseType, ObjectTypeIds.BaseObjectType);
            h.Types.AddSubtype(subType, baseType);
            h.Define = definition => definition
                .AddNodes(context =>
                [
                    CreateObject(context, "Base", h.Namespace, baseType),
                    CreateObject(context, "Sub", h.Namespace, subType)
                ])
                .OnInstanceOf<BaseObjectState>(
                    baseType,
                    (_, node) => seen.Add(node.BrowseName.Name!),
                    includeSubtypes: false);

            await h.ActivateAsync().ConfigureAwait(false);

            Assert.That(seen, Is.EqualTo(s_exactTypeOnly));
        }

        [Test]
        public async Task OnInstanceOfUpgradesPassiveNodesAsync()
        {
            using Harness h = CreateHarness();
            h.Define = definition => definition
                .AddNodes(context =>
                {
                    BaseObjectState parent = CreateObject(context, "Parent", h.Namespace, ObjectTypeIds.BaseObjectType);
                    BaseObjectState passive = CreateObject(context, "Folder", h.Namespace, ObjectTypeIds.FolderType);
                    passive.ReferenceTypeId = ReferenceTypeIds.Organizes;
                    parent.AddChild(passive);
                    return [parent];
                })
                .OnInstanceOf<FolderState>(
                    ObjectTypeIds.FolderType,
                    (_, folder) => folder.EventNotifier = EventNotifiers.SubscribeToEvents,
                    create: parent => new FolderState(parent));

            await h.ActivateAsync().ConfigureAwait(false);

            NodeState? active = h.Manager.AddressSpace.Find(new NodeId("Folder", h.Namespace));
            Assert.That(active, Is.InstanceOf<FolderState>());
            Assert.That(((FolderState)active!).EventNotifier, Is.EqualTo(EventNotifiers.SubscribeToEvents));
            var parentNode = (BaseObjectState)h.Manager.AddressSpace.Find(new NodeId("Parent", h.Namespace))!;
            var children = new List<BaseInstanceState>();
            parentNode.GetChildren(h.Context, children);
            Assert.That(children, Has.Member(active), "The parent holds the upgraded node");
        }

        [Test]
        public async Task OnNodeForMissingNodeFailsActivationUnlessOptionalAsync()
        {
            using Harness required = CreateHarness(definition => definition
                .OnNode<BaseObjectState>(new NodeId("Missing", 1), (_, _) => { }));
            ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await required.ActivateAsync().ConfigureAwait(false));
            Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));

            using Harness optional = CreateHarness(definition => definition
                .OnNode<BaseObjectState>(new NodeId("Missing", 1), (_, _) => { }, optional: true));
            await Assert.DoesNotThrowAsync(async () => await optional.ActivateAsync().ConfigureAwait(false));
        }

        [Test]
        public async Task EditorAddUnderParentKeepsReferencesAndEmitsModelChangeAsync()
        {
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context => [CreateObject(context, "Parent", 0, ObjectTypeIds.FolderType)]));
            await h.ActivateAsync().ConfigureAwait(false);
            NodeState parent = h.Manager.AddressSpace.Find(h.Manager.PredefinedNodes.Keys.Single())!;
            Assert.That(h.Events, Is.Empty, "Activation emits no model change");

            BaseObjectState child = CreateObject(h.Context, "Child", h.Namespace, ObjectTypeIds.BaseObjectType);
            NodeState added = await h.Manager.AddressSpace
                .AddNodeAsync(child, new AddNodeOptions { ParentId = parent.NodeId })
                .ConfigureAwait(false);

            Assert.That(added, Is.SameAs(child));
            Assert.That(child.Parent, Is.SameAs(parent));
            Assert.That(child.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasComponent));
            var children = new List<BaseInstanceState>();
            parent.GetChildren(h.Context, children);
            Assert.That(children, Has.Member(child));
            Assert.That(h.Events.OfType<GeneralModelChangeEventState>().Count(), Is.EqualTo(1));

            await h.Manager.AddressSpace
                .AddNodeAsync(
                    CreateObject(h.Context, "Silent", h.Namespace, ObjectTypeIds.BaseObjectType),
                    new AddNodeOptions { ParentId = parent.NodeId, EmitModelChange = false })
                .ConfigureAwait(false);
            Assert.That(h.Events, Has.Count.EqualTo(1), "EmitModelChange = false suppresses the event");
        }

        [Test]
        public async Task EditorRemoveDropsSubtreeAndNotifiesObserversAsync()
        {
            using Harness h = CreateHarness(
                definition => definition.AddNodes(context => [CreateTree(context, 0)]));
            await h.ActivateAsync().ConfigureAwait(false);

            bool removed = await h.Manager.AddressSpace
                .RemoveNodeAsync(new NodeId("Root.A", h.Namespace))
                .ConfigureAwait(false);

            Assert.That(removed, Is.True);
            Assert.That(Ids(h.Manager), Is.EquivalentTo(s_remainingIds));
            Assert.That(
                h.Manager.Removed.Select(id => Name(id)),
                Is.EquivalentTo(s_removedIds));
            var root = (BaseObjectState)h.Manager.AddressSpace.Find(new NodeId("Root", h.Namespace))!;
            var children = new List<BaseInstanceState>();
            root.GetChildren(h.Context, children);
            Assert.That(children.Select(c => c.BrowseName.Name), Is.EqualTo(s_remainingChildren));
            Assert.That(h.Events.OfType<GeneralModelChangeEventState>().Count(), Is.EqualTo(1));
        }

        [Test]
        public async Task EditorReferencesStayConsistentAsync()
        {
            using Harness h = CreateHarness(definition => definition.AddNodes(context =>
            [
                CreateObject(context, "Source", 0, ObjectTypeIds.BaseObjectType),
                CreateObject(context, "Target", 0, ObjectTypeIds.BaseObjectType)
            ]));
            await h.ActivateAsync().ConfigureAwait(false);
            NodeState source = h.Manager.AddressSpace.Find(new NodeId("Source", h.Namespace))!;
            NodeState target = h.Manager.AddressSpace.Find(new NodeId("Target", h.Namespace))!;

            await h.Manager.AddressSpace
                .AddReferenceAsync(source.NodeId, ReferenceTypeIds.Organizes, false, target.NodeId)
                .ConfigureAwait(false);

            Assert.That(source.ReferenceExists(ReferenceTypeIds.Organizes, false, target.NodeId), Is.True);
            Assert.That(target.ReferenceExists(ReferenceTypeIds.Organizes, true, source.NodeId), Is.True);

            bool removed = await h.Manager.AddressSpace
                .RemoveReferenceAsync(source.NodeId, ReferenceTypeIds.Organizes, false, target.NodeId)
                .ConfigureAwait(false);

            Assert.That(removed, Is.True);
            Assert.That(source.ReferenceExists(ReferenceTypeIds.Organizes, false, target.NodeId), Is.False);
            Assert.That(target.ReferenceExists(ReferenceTypeIds.Organizes, true, source.NodeId), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AddAssignsTheNodeIdOfATypeBeforeItsParentReferencesItAsync(bool synchronous)
        {
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context => [CreateObject(context, "Parent", 0, ObjectTypeIds.FolderType)]));
            await h.ActivateAsync().ConfigureAwait(false);
            NodeState parent = h.Manager.AddressSpace.Find(new NodeId("Parent", h.Namespace))!;
            BaseObjectTypeState type = CreateType(h.Context, "NewType", null);
            type.NodeId = NodeId.Null;
            var options = new AddNodeOptions
            {
                ParentId = parent.NodeId,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                NodeIds = NodeIdAssignment.Assign
            };

            NodeState added = synchronous
                ? h.Manager.AddressSpace.AddNode(type, options)
                : await h.Manager.AddressSpace.AddNodeAsync(type, options).ConfigureAwait(false);

            Assert.That(added.NodeId.IsNull, Is.False);
            Assert.That(h.Manager.AddressSpace.Find(added.NodeId), Is.SameAs(type));
            Assert.That(parent.ReferenceExists(ReferenceTypeIds.Organizes, false, added.NodeId), Is.True);
            Assert.That(type.ReferenceExists(ReferenceTypeIds.Organizes, true, parent.NodeId), Is.True);
        }

        [Test]
        public async Task EditorInsideInstanceHookIsRejectedAsync()
        {
            using Harness h = CreateHarness(definition => definition
                .OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    (context, _) => context.NodeManager.AddressSpace.AddNode(
                        CreateObject(context.SystemContext, "Nested", 1, ObjectTypeIds.BaseObjectType)),
                    includeSubtypes: false));
            await h.ActivateAsync().ConfigureAwait(false);

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await h.Manager.AddressSpace
                .AddNodeAsync(CreateObject(h.Context, "Folder", h.Namespace, ObjectTypeIds.FolderType))
                .ConfigureAwait(false));
        }

        [Test]
        public async Task EditorInsideAsyncEditCallbackIsRejectedAsync()
        {
            using Harness h = CreateHarness();
            await h.ActivateAsync().ConfigureAwait(false);
            await h.Manager.AddressSpace
                .AddNodeAsync(CreateObject(h.Context, "Existing", h.Namespace, ObjectTypeIds.BaseObjectType))
                .ConfigureAwait(false);
            var existing = (BaseInstanceState)h.Manager.AddressSpace.Find(new NodeId("Existing", h.Namespace))!;
            BaseObjectState replacement =
                CreateObject(h.Context, "Existing", h.Namespace, ObjectTypeIds.FolderType);

            // The callback runs inside the async edit: the nested edit must throw, not
            // wait on the gate the outer edit holds.
            Task replace = h.Manager.AddressSpace.ReplaceInstanceAsync(
                existing,
                replacement,
                new ReplaceInstanceOptions
                {
                    OnReplaced = _ => h.Manager.AddressSpace.AddNode(
                        CreateObject(h.Context, "Nested", h.Namespace, ObjectTypeIds.BaseObjectType))
                }).AsTask();
            Task finished = await Task.WhenAny(replace, Task.Delay(TimeSpan.FromSeconds(30)))
                .ConfigureAwait(false);

            Assert.That(finished, Is.SameAs(replace), "The nested edit waited on the edit gate.");
            Assert.That(async () => await replace.ConfigureAwait(false), Throws.InvalidOperationException);

            // The gate was released: a later edit goes through.
            await h.Manager.AddressSpace
                .AddNodeAsync(CreateObject(h.Context, "Later", h.Namespace, ObjectTypeIds.BaseObjectType))
                .ConfigureAwait(false);
            Assert.That(h.Manager.AddressSpace.Find(new NodeId("Later", h.Namespace)), Is.Not.Null);
        }

        [Test]
        public async Task RemovalCallbackOfAReplacementCannotEditAsync()
        {
            using Harness h = CreateHarness();
            await h.ActivateAsync().ConfigureAwait(false);
            BaseObjectState existing = CreateObject(h.Context, "Existing", h.Namespace, ObjectTypeIds.BaseObjectType);
            await h.Manager.AddressSpace.AddNodeAsync(existing).ConfigureAwait(false);
            Exception? rejected = null;
            h.Manager.NodeRemoved = async _ =>
            {
                try
                {
                    await h.Manager.AddressSpace
                        .AddNodeAsync(CreateObject(h.Context, "Nested", h.Namespace, ObjectTypeIds.BaseObjectType))
                        .ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    rejected = ex;
                }
            };
            BaseObjectState replacement = CreateObject(h.Context, "Existing", h.Namespace, ObjectTypeIds.FolderType);

            Task replace = h.Manager.AddressSpace.ReplaceInstanceAsync(existing, replacement).AsTask();
            Task finished = await Task.WhenAny(replace, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);

            Assert.That(finished, Is.SameAs(replace), "The nested edit waited on the edit gate.");
            await replace.ConfigureAwait(false);
            Assert.That(rejected, Is.Not.Null);
            Assert.That(h.Manager.AddressSpace.Find(existing.NodeId), Is.SameAs(replacement));

            // a plain removal does not hold the gate: its callback may edit.
            rejected = null;
            await h.Manager.AddressSpace.RemoveNodeAsync(replacement).ConfigureAwait(false);
            Assert.That(rejected, Is.Null);
            Assert.That(h.Manager.AddressSpace.Find(new NodeId("Nested", h.Namespace)), Is.Not.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ActivationStagesAReferenceOfASharedSourceAsync(bool fails)
        {
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context =>
                [
                    CreateObject(context, "Shared", 0, ObjectTypeIds.FolderType),
                    CreateObject(context, "Target", 0, ObjectTypeIds.BaseObjectType)
                ])
                .Configure(async (activation, ct) =>
                {
                    ushort ns = activation.NamespaceIndexes[0];
                    await activation.Editor
                        .AddReferenceAsync(
                            new NodeId("Shared", ns), ReferenceTypeIds.Organizes, false, new NodeId("Target", ns), ct)
                        .ConfigureAwait(false);
                    if (fails)
                    {
                        throw new InvalidOperationException("A later configure step fails.");
                    }
                }));
            // another manager serves a copy of the source.
            h.Master
                .Setup(m => m.GetManagerHandleAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns((NodeId id, CancellationToken _) => new ValueTask<(NodeHandle?, IAsyncNodeManager?)>(
                    (new NodeHandle { NodeId = id }, new Mock<IAsyncNodeManager>().Object)));
            var host = new Dictionary<NodeId, IList<IReference>>();

            async Task ActivateAsync() => await h.Manager.CreateAddressSpaceAsync(host).ConfigureAwait(false);
            if (fails)
            {
                Assert.That(ActivateAsync, Throws.InvalidOperationException);
                Assert.That(host, Is.Empty);
            }
            else
            {
                await ActivateAsync().ConfigureAwait(false);
                var sharedId = new NodeId("Shared", h.Namespace);
                var targetId = new NodeId("Target", h.Namespace);
                Assert.That(host[sharedId].Single().TargetId, Is.EqualTo(new ExpandedNodeId(targetId)));
                Assert.That(
                    h.Manager.AddressSpace.Find(sharedId)!
                        .ReferenceExists(ReferenceTypeIds.Organizes, false, targetId),
                    Is.True);
            }
            h.Master.Verify(
                m => m.AddReferencesAsync(
                    It.IsAny<NodeId>(), It.IsAny<IList<IReference>>(), It.IsAny<CancellationToken>()),
                Times.Never,
                "nothing is published before the activation is sealed");
        }

        [Test]
        public async Task HooksThatEditEachOthersManagerAreRejectedAsync()
        {
            var harnesses = new Harness[2];
            TaskCompletionSource<bool>[] entered = new[]
            {
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            using Harness first = harnesses[0] = CreateHarness(Define(0));
            using Harness second = harnesses[1] = CreateHarness(Define(1));
            await first.ActivateAsync().ConfigureAwait(false);
            await second.ActivateAsync().ConfigureAwait(false);

            // both hooks hold the gate of their own manager when they edit the other one.
            Task[] adds = [Add(first, "First"), Add(second, "Second")];
            var all = Task.WhenAll(adds);
            Task finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);

            Assert.That(finished, Is.SameAs(all), "The nested edits waited on each other.");
            foreach (Task add in adds)
            {
                Assert.That(async () => await add.ConfigureAwait(false), Throws.InvalidOperationException);
            }
            Assert.That(first.Manager.PredefinedNodes, Is.Empty);
            Assert.That(second.Manager.PredefinedNodes, Is.Empty);

            static Task Add(Harness harness, string id)
            {
                return harness.Manager.AddressSpace
                    .AddNodeAsync(CreateObject(harness.Context, id, harness.Namespace, ObjectTypeIds.FolderType))
                    .AsTask();
            }

            Action<AddressSpaceDefinitionBuilder> Define(int index)
            {
                return definition => definition.OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    async (_, _) =>
                    {
                        entered[index].TrySetResult(true);
                        await entered[1 - index].Task.ConfigureAwait(false);
                        Harness other = harnesses[1 - index];
                        await other.Manager.AddressSpace
                            .AddNodeAsync(CreateObject(
                                other.Context, "Nested", other.Namespace, ObjectTypeIds.BaseObjectType))
                            .ConfigureAwait(false);
                    },
                    includeSubtypes: false);
            }
        }

        [Test]
        public async Task CompletedHookResultIsConsumedAsync()
        {
            var source = new CompletedSource();
            using Harness h = CreateHarness(definition => definition
                .OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    (_, _) => new ValueTask(source, 0),
                    includeSubtypes: false));
            await h.ActivateAsync().ConfigureAwait(false);

            await h.Manager.AddressSpace
                .AddNodeAsync(CreateObject(h.Context, "Folder", h.Namespace, ObjectTypeIds.FolderType))
                .ConfigureAwait(false);

            Assert.That(source.Consumed, Is.EqualTo(1), "a pooled source would never be released");
        }

        private sealed class CompletedSource : IValueTaskSource
        {
            public int Consumed { get; private set; }

            public void GetResult(short token)
            {
                Consumed++;
            }

            public ValueTaskSourceStatus GetStatus(short token)
            {
                return ValueTaskSourceStatus.Succeeded;
            }

            public void OnCompleted(
                Action<object?> continuation,
                object? state,
                short token,
                ValueTaskSourceOnCompletedFlags flags)
            {
                continuation(state);
            }
        }

        [Test]
        public async Task WorkAHookStartedMayEditOnceTheHookReturnedAsync()
        {
            var hookReturned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<NodeState>? background = null;
            using Harness h = CreateHarness(definition => definition
                .OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    (context, _) => background = AddLaterAsync((AsyncCustomNodeManager)context.NodeManager),
                    includeSubtypes: false));
            await h.ActivateAsync().ConfigureAwait(false);

            await h.Manager.AddressSpace
                .AddNodeAsync(CreateObject(h.Context, "Folder", h.Namespace, ObjectTypeIds.FolderType))
                .ConfigureAwait(false);
            hookReturned.SetResult(true);

            NodeState added = await background!.ConfigureAwait(false);
            Assert.That(h.Manager.AddressSpace.Find(new NodeId("Later", h.Namespace)), Is.SameAs(added));

            async Task<NodeState> AddLaterAsync(AsyncCustomNodeManager manager)
            {
                await hookReturned.Task.ConfigureAwait(false);
                return await manager.AddressSpace
                    .AddNodeAsync(CreateObject(manager.SystemContext, "Later", 0, ObjectTypeIds.BaseObjectType))
                    .ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedAddUnderAForeignParentLeavesNoNodeAsync(bool parentIsServed)
        {
            using Harness h = CreateHarness();
            await h.ActivateAsync().ConfigureAwait(false);
            var parentId = new NodeId("Foreign", 0);
            if (parentIsServed)
            {
                h.Master
                    .Setup(m => m.GetManagerHandleAsync(parentId, It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<(NodeHandle?, IAsyncNodeManager?)>(
                        (new NodeHandle { NodeId = parentId }, new Mock<IAsyncNodeManager>().Object)));
                h.Master
                    .Setup(m => m.AddReferencesAsync(
                        parentId, It.IsAny<IList<IReference>>(), It.IsAny<CancellationToken>()))
                    .Throws(new ServiceResultException(StatusCodes.BadNodeIdUnknown));
            }
            BaseObjectState node = CreateObject(h.Context, "Orphan", h.Namespace, ObjectTypeIds.FolderType);
            node.AddChild(CreateObject(h.Context, "Orphan.Child", h.Namespace, ObjectTypeIds.BaseObjectType, "Child"));

            ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await h.Manager.AddressSpace
                    .AddNodeAsync(node, new AddNodeOptions { ParentId = parentId })
                    .ConfigureAwait(false));

            Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            Assert.That(h.Manager.PredefinedNodes, Is.Empty);
            Assert.That(
                h.Manager.Removed,
                Has.Count.EqualTo(parentIsServed ? 2 : 0),
                "observers see the removal of the nodes they were told about");
            Assert.That(node.ReferenceExists(ReferenceTypeIds.HasComponent, true, parentId), Is.False);
            Assert.That(h.Events, Is.Empty);
        }

        private static Harness CreateHarnessWithFailingHook()
        {
            return CreateHarness(definition => definition
                .OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    (_, _) => throw new InvalidOperationException("The hook of the second child failed."),
                    includeSubtypes: false));
        }

        private static BaseObjectState CreateSubtreeWithFailingChild(Harness h, string id)
        {
            BaseObjectState root = CreateObject(h.Context, id, h.Namespace, ObjectTypeIds.BaseObjectType);
            root.AddChild(CreateObject(h.Context, id + ".A", h.Namespace, ObjectTypeIds.BaseObjectType, "A"));
            root.AddChild(CreateObject(h.Context, id + ".B", h.Namespace, ObjectTypeIds.FolderType, "B"));
            return root;
        }

        [TestCase("AddNodeAsync")]
        [TestCase("AddNode")]
        [TestCase("CreateInstanceAsync")]
        public async Task FailingChildHookLeavesTheAddressSpaceUnchangedAsync(string operation)
        {
            using Harness h = CreateHarnessWithFailingHook();
            await h.ActivateAsync().ConfigureAwait(false);
            IAddressSpaceEditor editor = h.Manager.AddressSpace;
            BaseObjectState parent = CreateObject(h.Context, "Parent", h.Namespace, ObjectTypeIds.BaseObjectType);
            await editor.AddNodeAsync(parent, new AddNodeOptions { EmitModelChange = false }).ConfigureAwait(false);
            BaseObjectState root = CreateSubtreeWithFailingChild(h, "Root");
            var options = new AddNodeOptions { ParentId = parent.NodeId };

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                switch (operation)
                {
                    case "AddNode":
                        editor.AddNode(root, options);
                        break;
                    case "CreateInstanceAsync":
                        await editor
                            .CreateInstanceAsync(parent.NodeId, ReferenceTypeIds.HasComponent, root.BrowseName, root)
                            .ConfigureAwait(false);
                        break;
                    default:
                        await editor.AddNodeAsync(root, options).ConfigureAwait(false);
                        break;
                }
            });

            Assert.That(h.Manager.PredefinedNodes.Keys, Is.EqualTo(new[] { parent.NodeId }));
            var children = new List<BaseInstanceState>();
            parent.GetChildren(h.Context, children);
            Assert.That(children, Is.Empty, "the parent keeps no link to the node that was not added");
            Assert.That(h.Events, Is.Empty);

            // the gate is free again.
            await editor.AddNodeAsync(CreateObject(h.Context, "Later", h.Namespace, ObjectTypeIds.BaseObjectType))
                .ConfigureAwait(false);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedAddCanBeRetriedWithTheSameSubtreeAsync(bool replacedByHook)
        {
            bool fail = true;
            using Harness h = CreateHarness(definition =>
            {
                definition.OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    (_, _) =>
                    {
                        if (fail)
                        {
                            throw new InvalidOperationException("The hook of the second child failed.");
                        }
                    },
                    includeSubtypes: false);
                if (replacedByHook)
                {
                    definition.OnInstanceOf<FolderState>(
                        ObjectTypeIds.BaseObjectType,
                        (_, _) => { },
                        create: parent => new FolderState(parent),
                        includeSubtypes: false);
                }
            });
            await h.ActivateAsync().ConfigureAwait(false);
            IAddressSpaceEditor editor = h.Manager.AddressSpace;
            BaseObjectState root = CreateSubtreeWithFailingChild(h, "Root");
            // a child in a typed slot of its parent.
            var typed = new BaseDataVariableState(root)
            {
                NodeId = new NodeId("Root.V", h.Namespace),
                BrowseName = new QualifiedName("V", h.Namespace),
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                ReferenceTypeId = ReferenceTypeIds.HasComponent
            };
            typed.EnumStrings = new PropertyState<ArrayOf<LocalizedText>>.Implementation<VariantBuilder>(typed)
            {
                NodeId = new NodeId("Root.V.EnumStrings", h.Namespace),
                BrowseName = new QualifiedName(BrowseNames.EnumStrings),
                ReferenceTypeId = ReferenceTypeIds.HasProperty
            };
            var before = new List<BaseInstanceState>();
            root.GetChildren(h.Context, before);
            root.RemoveChild(before[1]);
            root.AddChild(typed);
            root.AddChild(before[1]);
            before.Insert(1, typed);

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await editor.AddNodeAsync(root).ConfigureAwait(false));

            var after = new List<BaseInstanceState>();
            root.GetChildren(h.Context, after);
            Assert.That(after, Is.EquivalentTo(before));
            Assert.That(after.Select(child => child.Parent), Is.All.SameAs(root));
            Assert.That(typed.EnumStrings, Is.Not.Null, "the typed child is back in its slot");
            Assert.That(h.Manager.PredefinedNodes, Is.Empty);

            fail = false;
            await editor.AddNodeAsync(root).ConfigureAwait(false);

            Assert.That(h.Manager.PredefinedNodes, Has.Count.EqualTo(5));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedAddKeepsTheNodesThatWereIndexedBeforeAsync(bool synchronous)
        {
            using Harness h = CreateHarnessWithFailingHook();
            await h.ActivateAsync().ConfigureAwait(false);
            IAddressSpaceEditor editor = h.Manager.AddressSpace;
            BaseObjectState kept = CreateObject(h.Context, "Kept", h.Namespace, ObjectTypeIds.BaseObjectType, "Kept");
            BaseObjectState displaced = CreateObject(h.Context, "Root.A", h.Namespace, ObjectTypeIds.BaseObjectType);
            await editor.AddNodeAsync(kept).ConfigureAwait(false);
            await editor.AddNodeAsync(displaced).ConfigureAwait(false);
            BaseObjectState root = CreateSubtreeWithFailingChild(h, "Root");
            root.AddChild(kept);

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                if (synchronous)
                {
                    editor.AddNode(root);
                    return;
                }
                await editor.AddNodeAsync(root).ConfigureAwait(false);
            });

            Assert.That(h.Manager.PredefinedNodes.Keys, Is.EquivalentTo(new[] { kept.NodeId, displaced.NodeId }));
            Assert.That(editor.Find(kept.NodeId), Is.SameAs(kept));
            Assert.That(editor.Find(displaced.NodeId), Is.SameAs(displaced), "the displaced node is back");
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task EditFromACreateCallbackIsRejectedAsync(bool synchronous, bool replacedByHook)
        {
            EditingObjectState? created = null;
            using Harness h = CreateHarness(definition =>
            {
                if (replacedByHook)
                {
                    definition.OnInstanceOf<EditingObjectState>(
                        ObjectTypeIds.FolderType,
                        (_, _) => { },
                        create: _ => created!,
                        includeSubtypes: false);
                }
            });
            await h.ActivateAsync().ConfigureAwait(false);
            IAddressSpaceEditor editor = h.Manager.AddressSpace;
            created = new EditingObjectState(() => editor.AddNode(
                CreateObject(h.Context, "Nested", h.Namespace, ObjectTypeIds.BaseObjectType)))
            {
                NodeId = new NodeId("Created", h.Namespace),
                BrowseName = new QualifiedName("Created", h.Namespace),
                TypeDefinitionId = ObjectTypeIds.BaseObjectType
            };
            NodeState added = replacedByHook
                ? CreateObject(h.Context, "Created", h.Namespace, ObjectTypeIds.FolderType)
                : created;

            var add = Task.Run(async () =>
            {
                if (synchronous)
                {
                    editor.AddNode(added);
                    return;
                }
                await editor.AddNodeAsync(added).ConfigureAwait(false);
            });
            Task finished = await Task.WhenAny(add, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);

            Assert.That(finished, Is.SameAs(add), "The nested edit waited on the edit gate.");
            Assert.That(async () => await add.ConfigureAwait(false), Throws.InvalidOperationException);
            Assert.That(h.Manager.PredefinedNodes, Is.Empty);
        }

        private sealed class EditingObjectState : BaseObjectState
        {
            public EditingObjectState(Action edit)
                : base(null)
            {
                m_edit = edit;
            }

            protected override void OnAfterCreate(
                ISystemContext context,
                NodeState node,
                CancellationToken ct = default)
            {
                base.OnAfterCreate(context, node, ct);
                m_edit();
            }

            private readonly Action m_edit;
        }

        [Test]
        public async Task ActivationDropsReferencesStagedFromANodeItRemovesAgainAsync()
        {
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context =>
                [
                    CreateObject(context, "Shared", 0, ObjectTypeIds.FolderType),
                    CreateObject(context, "Target", 0, ObjectTypeIds.BaseObjectType)
                ])
                .Configure(async (activation, ct) =>
                {
                    var sharedId = new NodeId("Shared", activation.NamespaceIndexes[0]);
                    await activation.Editor
                        .AddReferenceAsync(
                            sharedId,
                            ReferenceTypeIds.Organizes,
                            false,
                            new NodeId("Target", activation.NamespaceIndexes[0]),
                            ct)
                        .ConfigureAwait(false);
                    await activation.Editor.RemoveNodeAsync(sharedId, ct).ConfigureAwait(false);
                }));
            // another manager serves a copy of the source.
            h.Master
                .Setup(m => m.GetManagerHandleAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns((NodeId id, CancellationToken _) => new ValueTask<(NodeHandle?, IAsyncNodeManager?)>(
                    (new NodeHandle { NodeId = id }, new Mock<IAsyncNodeManager>().Object)));
            var host = new Dictionary<NodeId, IList<IReference>>();

            await h.Manager.CreateAddressSpaceAsync(host).ConfigureAwait(false);

            Assert.That(host, Is.Empty, "the edge was removed with its source");
            var targetId = new NodeId("Target", h.Namespace);
            h.Master.Verify(
                m => m.RemoveReferencesAsync(
                    It.Is<List<LocalReference>>(removed => removed.Any(r =>
                        r.SourceId == targetId && r.IsInverse && r.ReferenceTypeId == ReferenceTypeIds.Organizes)),
                    It.IsAny<CancellationToken>()),
                Times.Once,
                "the target loses its end of the edge");
        }

        [Test]
        public async Task SynchronousAddRejectsAsynchronousHooksAsync()
        {
            using Harness h = CreateHarness(definition => definition
                .OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    async (_, _) => await Task.Delay(10).ConfigureAwait(false),
                    includeSubtypes: false));
            await h.ActivateAsync().ConfigureAwait(false);

            ServiceResultException? ex = Assert.Throws<ServiceResultException>(() => h.Manager.AddressSpace
                .AddNode(CreateObject(h.Context, "Folder", h.Namespace, ObjectTypeIds.FolderType)));
            Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));

            NodeState added = await h.Manager.AddressSpace
                .AddNodeAsync(CreateObject(h.Context, "AsyncFolder", h.Namespace, ObjectTypeIds.FolderType))
                .ConfigureAwait(false);
            Assert.That(h.Manager.AddressSpace.Find(added.NodeId), Is.SameAs(added));
        }

        [Test]
        public async Task ConfigureStepEditsDoNotEmitModelChangesAsync()
        {
            using Harness h = CreateHarness(definition => definition.Configure(async (activation, ct) =>
                await activation.Editor
                    .AddNodeAsync(
                        CreateObject(activation.SystemContext, "Configured", activation.NamespaceIndexes[0],
                            ObjectTypeIds.BaseObjectType),
                        ct)
                    .ConfigureAwait(false)));

            await h.ActivateAsync().ConfigureAwait(false);

            Assert.That(h.Manager.AddressSpace.Find(new NodeId("Configured", h.Namespace)), Is.Not.Null);
            Assert.That(h.Events, Is.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ActivationHandsStagedReferencesToTheHostOnlyOnSuccessAsync(bool fail)
        {
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context => [CreateObject(context, "Staged", 0, ObjectTypeIds.BaseObjectType)])
                .Configure(async (activation, ct) => await activation.Editor
                    .AddReferenceAsync(
                        new NodeId("Staged", activation.NamespaceIndexes[0]),
                        ReferenceTypeIds.Organizes,
                        true,
                        ObjectIds.ObjectsFolder,
                        ct)
                    .ConfigureAwait(false))
                .Configure((_, _) =>
                {
                    if (fail)
                    {
                        throw new InvalidOperationException("The configure step failed.");
                    }
                    return default;
                }));
            var host = new Dictionary<NodeId, IList<IReference>>();

            if (fail)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await h.Manager.CreateAddressSpaceAsync(host).ConfigureAwait(false));
                Assert.That(h.Manager.PredefinedNodes, Is.Empty, "the activation rolled back its nodes");
                Assert.That(host, Is.Empty, "a failed activation hands no reference to the host");
                return;
            }

            await h.Manager.CreateAddressSpaceAsync(host).ConfigureAwait(false);
            Assert.That(host.ContainsKey(ObjectIds.ObjectsFolder), Is.True);
            Assert.That(
                host[ObjectIds.ObjectsFolder].Any(r =>
                    !r.IsInverse && r.TargetId == new NodeId("Staged", h.Namespace)),
                Is.True,
                "the sealed activation hands the staged reference to the host");
        }

        private static readonly string[] s_keptAndRolledBack = ["Kept", "RolledBack"];

        [Test]
        public async Task ActivationDropsStagedReferencesToANodeItRemovesAgainAsync()
        {
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context =>
                [
                    CreateObject(context, "Kept", 0, ObjectTypeIds.BaseObjectType),
                    CreateObject(context, "RolledBack", 0, ObjectTypeIds.BaseObjectType)
                ])
                .Configure(async (activation, ct) =>
                {
                    foreach (string name in s_keptAndRolledBack)
                    {
                        await activation.Editor
                            .AddReferenceAsync(
                                new NodeId(name, activation.NamespaceIndexes[0]),
                                ReferenceTypeIds.Organizes,
                                true,
                                ObjectIds.ObjectsFolder,
                                ct)
                            .ConfigureAwait(false);
                    }
                    await activation.Editor
                        .RemoveNodeAsync(new NodeId("RolledBack", activation.NamespaceIndexes[0]), cancellationToken: ct)
                        .ConfigureAwait(false);
                }));
            var host = new Dictionary<NodeId, IList<IReference>>();

            await h.Manager.CreateAddressSpaceAsync(host).ConfigureAwait(false);

            IList<IReference> references = host[ObjectIds.ObjectsFolder];
            Assert.That(references.Any(r => r.TargetId == new NodeId("Kept", h.Namespace)), Is.True);
            Assert.That(
                references.Any(r => r.TargetId == new NodeId("RolledBack", h.Namespace)),
                Is.False,
                "a node removed during activation leaves no staged reference for the host");
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ActivationPublishesNoReferenceAConfigureStepRemovedAgainAsync(bool localIsSource)
        {
            bool removed = false;
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context => [CreateObject(context, "Local", 0, ObjectTypeIds.BaseObjectType)])
                .Configure(async (activation, ct) =>
                {
                    var localId = new NodeId("Local", activation.NamespaceIndexes[0]);
                    NodeId sourceId = localIsSource ? localId : ObjectIds.ObjectsFolder;
                    NodeId targetId = localIsSource ? ObjectIds.ObjectsFolder : localId;
                    await activation.Editor
                        .AddReferenceAsync(sourceId, ReferenceTypeIds.Organizes, localIsSource, targetId, ct)
                        .ConfigureAwait(false);
                    await activation.Editor
                        .AddReferenceAsync(sourceId, ReferenceTypeIds.HasComponent, localIsSource, targetId, ct)
                        .ConfigureAwait(false);
                    removed = await activation.Editor
                        .RemoveReferenceAsync(sourceId, ReferenceTypeIds.Organizes, localIsSource, targetId, ct)
                        .ConfigureAwait(false);
                }));
            var host = new Dictionary<NodeId, IList<IReference>>();

            await h.Manager.CreateAddressSpaceAsync(host).ConfigureAwait(false);

            Assert.That(removed, Is.True);
            Assert.That(
                host[ObjectIds.ObjectsFolder].Select(r => r.ReferenceTypeId),
                Is.EqualTo(new[] { ReferenceTypeIds.HasComponent }),
                "only the reference that was not removed is handed to the host");
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedActivationUndoesTheTypesItRegisteredAheadAsync(bool alreadyRegistered)
        {
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context =>
                [
                    CreateObject(context, "Failing", 0, ObjectTypeIds.FolderType),
                    CreateType(context, "SubType", "BaseType"),
                    CreateType(context, "BaseType", null)
                ])
                .OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    (_, _) => throw new InvalidOperationException("The instance hook failed."),
                    includeSubtypes: false));
            var baseTypeId = new NodeId("BaseType", h.Namespace);
            var subTypeId = new NodeId("SubType", h.Namespace);
            if (alreadyRegistered)
            {
                h.Types.AddSubtype(baseTypeId, ObjectTypeIds.BaseObjectType);
            }

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await h.ActivateAsync().ConfigureAwait(false));

            Assert.That(h.Manager.PredefinedNodes, Is.Empty);
            Assert.That(h.Types.IsKnown(subTypeId), Is.False, "a type that was never indexed stayed registered");
            Assert.That(
                h.Types.IsKnown(baseTypeId),
                Is.EqualTo(alreadyRegistered),
                "only a registration that existed before the activation is kept");
        }

        [Test]
        public async Task RejectedCreateInstanceLeavesTheParentUnchangedAsync()
        {
            NodeState? parent = null;
            using Harness h = CreateHarness(definition => definition
                .OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    async (context, _) => await context.NodeManager.AddressSpace
                        .CreateInstanceAsync(
                            parent!.NodeId,
                            ReferenceTypeIds.HasComponent,
                            new QualifiedName("Nested", parent.NodeId.NamespaceIndex),
                            new BaseObjectState(null))
                        .ConfigureAwait(false),
                    includeSubtypes: false));
            await h.ActivateAsync().ConfigureAwait(false);
            parent = await h.Manager.AddressSpace
                .AddNodeAsync(CreateObject(h.Context, "Parent", h.Namespace, ObjectTypeIds.BaseObjectType))
                .ConfigureAwait(false);
            var children = new List<BaseInstanceState>();

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await h.Manager.AddressSpace
                .AddNodeAsync(CreateObject(h.Context, "Folder", h.Namespace, ObjectTypeIds.FolderType))
                .ConfigureAwait(false));
            parent.GetChildren(h.Context, children);
            Assert.That(children, Is.Empty, "a re-entrant call links nothing");

            Assert.That(
                async () => await h.Manager.AddressSpace
                    .CreateInstanceAsync(
                        parent.NodeId,
                        ReferenceTypeIds.HasComponent,
                        new QualifiedName("Cancelled", h.Namespace),
                        new BaseObjectState(null),
                        new CancellationToken(true))
                    .ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
            parent.GetChildren(h.Context, children);
            Assert.That(children, Is.Empty, "a cancelled call links nothing");
        }

        [Test]
        public async Task RemoveByInstanceKeepsASameIdReplacementAsync()
        {
            using Harness h = CreateHarness(
                definition => definition.AddNodes(context => [CreateTree(context, 0)]));
            await h.ActivateAsync().ConfigureAwait(false);
            var id = new NodeId("Root.B", h.Namespace);
            NodeState original = h.Manager.AddressSpace.Find(id)!;

            Assert.That(await h.Manager.AddressSpace.RemoveNodeAsync(id).ConfigureAwait(false), Is.True);
            BaseObjectState replacement = CreateObject(h.Context, "Root.B", h.Namespace, ObjectTypeIds.BaseObjectType, "B");
            await h.Manager.AddressSpace.AddNodeAsync(replacement).ConfigureAwait(false);

            Assert.That(
                await h.Manager.AddressSpace.RemoveNodeAsync(original).ConfigureAwait(false),
                Is.False,
                "a stale instance does not remove the node now indexed under its NodeId");
            Assert.That(h.Manager.AddressSpace.Find(id), Is.SameAs(replacement));

            Assert.That(await h.Manager.AddressSpace.RemoveNodeAsync(replacement).ConfigureAwait(false), Is.True);
            Assert.That(h.Manager.AddressSpace.Find(id), Is.Null);
        }

        private static string[] Ids(DefinitionTestNodeManager manager)
        {
            return [.. manager.PredefinedNodes.Keys.Select(id => Name(id))];
        }

        private static string Name(NodeId id)
        {
            return id.TryGetValue(out string name) ? name : id.ToString();
        }

        private static BaseObjectState CreateTree(ISystemContext context, ushort ns)
        {
            BaseObjectState root = CreateObject(context, "Root", ns, ObjectTypeIds.FolderType);
            BaseObjectState a = CreateObject(context, "Root.A", ns, ObjectTypeIds.BaseObjectType, "A");
            BaseObjectState b = CreateObject(context, "Root.B", ns, ObjectTypeIds.BaseObjectType, "B");
            BaseObjectState leaf = CreateObject(context, "Root.A.Leaf", ns, ObjectTypeIds.BaseObjectType, "Leaf");
            root.AddChild(a);
            root.AddChild(b);
            a.AddChild(leaf);
            return root;
        }

        private static BaseObjectTypeState CreateType(ISystemContext context, string id, string? superType)
        {
            ushort ns = (ushort)context.NamespaceUris!.GetIndex(TestNamespaceUri);
            return new BaseObjectTypeState
            {
                NodeId = new NodeId(id, ns),
                BrowseName = new QualifiedName(id, ns),
                DisplayName = new LocalizedText(id),
                SuperTypeId = superType == null ? ObjectTypeIds.BaseObjectType : new NodeId(superType, ns)
            };
        }

        private static BaseObjectState CreateObject(
            ISystemContext context,
            string id,
            ushort ns,
            NodeId typeDefinitionId,
            string? browseName = null)
        {
            if (ns == 0)
            {
                ns = (ushort)context.NamespaceUris!.GetIndex(TestNamespaceUri);
            }
            var node = new BaseObjectState(null);
            node.CreateAsPredefinedNode(context);
            node.NodeId = new NodeId(id, ns);
            node.BrowseName = new QualifiedName(browseName ?? id, ns);
            node.DisplayName = new LocalizedText(browseName ?? id);
            node.TypeDefinitionId = typeDefinitionId;
            node.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            return node;
        }

        private static Harness CreateHarness(Action<AddressSpaceDefinitionBuilder>? define = null)
        {
            var mockServer = new Mock<IServerInternal>();
            var mockMasterNodeManager = new Mock<IMasterNodeManager>();
            var mockTelemetry = new Mock<ITelemetryContext>();

            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(TestNamespaceUri);

            var types = new TypeTable(namespaceTable);
            types.AddSubtype(ObjectTypeIds.BaseObjectType, NodeId.Null);
            types.AddSubtype(ObjectTypeIds.FolderType, ObjectTypeIds.BaseObjectType);

            var events = new List<IFilterTarget>();
            mockServer.Setup(s => s.NamespaceUris).Returns(namespaceTable);
            mockServer.Setup(s => s.ServerUris).Returns(new StringTable());
            mockServer.Setup(s => s.TypeTree).Returns(types);
            mockServer.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            mockServer.Setup(s => s.NodeManager).Returns(mockMasterNodeManager.Object);
            mockServer.Setup(s => s.NamespaceMetadata).Returns(new Mock<INamespaceMetadataService>().Object);
            mockServer.Setup(s => s.Telemetry).Returns(mockTelemetry.Object);
            var queueFactory = new MonitoredItemQueueFactory(mockTelemetry.Object);
            mockServer.Setup(s => s.MonitoredItemQueueFactory).Returns(queueFactory);
            mockServer.Setup(s => s.ReportEvent(It.IsAny<IFilterTarget>()))
                .Callback<IFilterTarget>(e =>
                {
                    lock (events)
                    {
                        events.Add(e);
                    }
                });
            mockMasterNodeManager
                .Setup(m => m.AddReferencesAsync(
                    It.IsAny<NodeId>(),
                    It.IsAny<IList<IReference>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask());
            mockMasterNodeManager
                .Setup(m => m.RemoveReferencesAsync(
                    It.IsAny<List<LocalReference>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask());

            var context = new ServerSystemContext(mockServer.Object);
            mockServer.Setup(s => s.DefaultSystemContext).Returns(context);

            var configuration = new ApplicationConfiguration
            {
                ServerConfiguration = new ServerConfiguration { MaxNotificationQueueSize = 100 }
            };
            var manager = new DefinitionTestNodeManager(
                mockServer.Object,
                configuration,
                new Mock<ILogger>().Object,
                TestNamespaceUri)
            {
                RequireNodeVersionForModelChange = false
            };
            var harness = new Harness(manager, queueFactory, types, events, mockMasterNodeManager);
            harness.Define = define;
            return harness;
        }

        private sealed class Harness : IDisposable
        {
            public Harness(
                DefinitionTestNodeManager manager,
                MonitoredItemQueueFactory queueFactory,
                TypeTable types,
                List<IFilterTarget> events,
                Mock<IMasterNodeManager> master)
            {
                Manager = manager;
                m_queueFactory = queueFactory;
                Types = types;
                Events = events;
                Master = master;
            }

            public Mock<IMasterNodeManager> Master { get; }

            public DefinitionTestNodeManager Manager { get; }

            public ServerSystemContext Context => Manager.SystemContext;

            public ushort Namespace => Manager.NamespaceIndexes[0];

            public TypeTable Types { get; }

            public List<IFilterTarget> Events { get; }

            public Action<AddressSpaceDefinitionBuilder>? Define
            {
                get => Manager.Define;
                set => Manager.Define = value;
            }

            public ValueTask ActivateAsync()
            {
                return Manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>());
            }

            public void Dispose()
            {
                Manager.Dispose();
                m_queueFactory.Dispose();
            }

            private readonly MonitoredItemQueueFactory m_queueFactory;
        }

        private sealed partial class DefinitionTestNodeManager : AsyncCustomNodeManager
        {
            public DefinitionTestNodeManager(
                IServerInternal server,
                ApplicationConfiguration configuration,
                ILogger logger,
                params string[] namespaceUris)
                : base(server.AsNodeProviderContext(), configuration, logger, namespaceUris)
            {
            }

            public Action<AddressSpaceDefinitionBuilder>? Define { get; set; }

            public new PredefinedNodeDictionary PredefinedNodes => base.PredefinedNodes;

            public List<NodeId> Removed { get; } = [];

            public Func<NodeState, ValueTask>? NodeRemoved { get; set; }

            protected override async ValueTask OnNodeRemovedAsync(
                NodeState node,
                CancellationToken cancellationToken = default)
            {
                if (NodeRemoved is { } nodeRemoved)
                {
                    await nodeRemoved(node).ConfigureAwait(false);
                }
                await base.OnNodeRemovedAsync(node, cancellationToken).ConfigureAwait(false);
            }

            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                Define?.Invoke(definition);
            }

            protected override void OnPredefinedNodeRemoved(ISystemContext context, NodeState node)
            {
                lock (Removed)
                {
                    Removed.Add(node.NodeId);
                }
                base.OnPredefinedNodeRemoved(context, node);
            }
        }
    }
}
