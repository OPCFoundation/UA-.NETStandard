// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    public partial class AsyncCustomNodeManagerTests
    {
        /// <summary>
        /// A held input property cannot be introduced through the method's typed slot.
        /// </summary>
        [Test]
        public async Task RemovalRejectsTypedInputArgumentsAsync()
        {
            var method = new MethodState(null);
            var input = new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(null);
            await VerifyTypedAttachmentAsync(
                method, input, BrowseNames.InputArguments,
                () => method.InputArguments, () => method.InputArguments = input).ConfigureAwait(false);
        }

        /// <summary>
        /// The output property has the same reservation as the input property.
        /// </summary>
        [Test]
        public async Task RemovalRejectsTypedOutputArgumentsAsync()
        {
            var method = new MethodState(null);
            var output = new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(null);
            await VerifyTypedAttachmentAsync(
                method, output, BrowseNames.OutputArguments,
                () => method.OutputArguments, () => method.OutputArguments = output).ConfigureAwait(false);
        }

        /// <summary>
        /// A data variable's hand-written property cannot introduce a held child.
        /// </summary>
        [Test]
        public async Task RemovalRejectsTypedEnumStringsAsync()
        {
            var variable = new BaseDataVariableState(null);
            var strings = new PropertyState<ArrayOf<LocalizedText>>.Implementation<VariantBuilder>(null);
            await VerifyTypedAttachmentAsync(
                variable, strings, BrowseNames.EnumStrings,
                () => variable.EnumStrings, () => variable.EnumStrings = strings).ConfigureAwait(false);
        }

        /// <summary>
        /// A generated setter cannot displace a captured child with an independently retained property.
        /// </summary>
        [Test]
        public async Task RemovalRejectsGeneratedRangeReplacementAsync()
        {
            var analog = new AnalogItemState(null);
            analog.EURange = PropertyState<Range>.With<StructureBuilder<Range>>(analog);
            var range = new PropertyState<Range>.Implementation<StructureBuilder<Range>>(null);
            await VerifyTypedAttachmentAsync(
                analog, range, BrowseNames.EURange,
                () => analog.EURange, () => analog.EURange = range).ConfigureAwait(false);
        }

        private async Task VerifyTypedAttachmentAsync(
            BaseInstanceState parent,
            PropertyState late,
            string browseName,
            Func<PropertyState?> read,
            Action attach)
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            BaseObjectState root = CreateRemovalNode(manager, "Root");
            parent.NodeId = new NodeId("Parent", manager.NamespaceIndex);
            parent.BrowseName = new QualifiedName("Parent", manager.NamespaceIndex);
            root.AddChild(parent);
            late.NodeId = new NodeId("Late", manager.NamespaceIndex);
            late.BrowseName = QualifiedName.From(browseName);
            late.ReferenceTypeId = ReferenceTypeIds.HasProperty;
            PropertyState? original = read();
            if (original != null)
            {
                original.NodeId = new NodeId("Original", manager.NamespaceIndex);
                original.BrowseName = late.BrowseName;
                original.ReferenceTypeId = ReferenceTypeIds.HasProperty;
            }
            await manager.AddressSpace.AddNodeAsync(root).ConfigureAwait(false);
            await manager.AddressSpace.AddNodeAsync(late).ConfigureAwait(false);
            using IDisposable? hold = dispatcher.TryAcquireRetainedNodeDependency(manager, late);
            Assert.That(hold, Is.Not.Null);
            parent.ClearChangeMasks(manager.SystemContext, false);

            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.NodeRemovedCallback = async (node, ct) =>
            {
                if (ReferenceEquals(node, root))
                {
                    entered.TrySetResult(true);
                    await resume.Task.WaitAsync(ct).ConfigureAwait(false);
                }
            };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<bool> removal = manager.AddressSpace.RemoveNodeAsync(root.NodeId, timeout.Token).AsTask();
            try
            {
                await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(manager.Find(parent.NodeId), Is.SameAs(parent));
                Assert.That(attach, Throws.InvalidOperationException);
                if (original == null)
                {
                    Assert.That(read(), Is.Null);
                }
                else
                {
                    if (original is PropertyState<Range> range)
                    {
                        var destination = new AnalogItemState(null);
                        Assert.That(() => destination.EURange = range, Throws.InvalidOperationException);
                        Assert.That(destination.EURange, Is.Null);
                    }
                    Assert.That(read(), Is.SameAs(original));
                    Assert.That(manager.Find(original.NodeId), Is.SameAs(original));
                    var copy = (NodeState)parent.Clone();
                    BaseInstanceState? copiedChild = copy.FindChild(manager.SystemContext, original.BrowseName);
                    Assert.That(copiedChild, Is.Not.SameAs(original));
                    Assert.That(copiedChild?.Parent, Is.SameAs(copy));
                }
                Assert.That(parent.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.None));
                Assert.That(late.Parent, Is.Null);
            }
            finally
            {
                resume.TrySetResult(true);
                await removal.ConfigureAwait(false);
            }

            Assert.That(manager.Find(parent.NodeId), Is.Null);
            Assert.That(manager.Find(late.NodeId), Is.SameAs(late));
            if (original != null)
            {
                Assert.That(manager.Find(original.NodeId), Is.Null);
                Assert.That(read(), Is.Null);
            }
            attach();
            Assert.That(read(), Is.SameAs(late));
            Assert.That(parent.ChangeMasks.HasFlag(NodeStateChangeMasks.Children), Is.True);
        }
    }
}
