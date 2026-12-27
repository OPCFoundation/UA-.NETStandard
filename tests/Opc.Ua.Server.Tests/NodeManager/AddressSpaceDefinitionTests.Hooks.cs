// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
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

        [Test]
        public void HooksRejectNullAndAFrozenDefinition()
        {
            var builder = new AddressSpaceDefinitionBuilder();
            Assert.That(() => builder.UseHistorian((Func<NodeState, IHistorianProvider?>)null!), Throws.ArgumentNullException);
            Assert.That(() => builder.ValidateMonitoringFilter(null!), Throws.ArgumentNullException);
            Assert.That(() => builder.OnDispose(null!), Throws.ArgumentNullException);

            builder.Build();
            Assert.That(() => builder.AllowNodeManagement(), Throws.InvalidOperationException);
            Assert.That(() => builder.OnDispose(() => default), Throws.InvalidOperationException);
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

            async Task TransferAsync(params IMonitoredItem[] items)
            {
                MonitoredItemOperation[] operations = NodeManagerOperations.CreateMonitoredItem(items, out _);
                await h.Manager.TransferMonitoredItemsAsync(
                    context, false, operations, new MonitoredItemTransferOptions()).ConfigureAwait(false);
            }

            static Mock<IMonitoredItem> CreateItem(ushort namespaceIndex)
            {
                var item = new Mock<IMonitoredItem>();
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
        }

        private sealed class TransferObserver : NodeManagerObserver
        {
            public List<IMonitoredItem> Transferred { get; } = [];

            public override ValueTask OnMonitoredItemsTransferredAsync(
                ServerSystemContext context,
                IReadOnlyList<IMonitoredItem> monitoredItems,
                CancellationToken cancellationToken)
            {
                Transferred.AddRange(monitoredItems);
                return default;
            }
        }
    }
}
