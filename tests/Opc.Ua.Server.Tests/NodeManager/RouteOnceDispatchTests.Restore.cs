// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

// the expected arrays are test data, created once per test.
#pragma warning disable CA1861

namespace Opc.Ua.Server.Tests.NodeManager
{
    public sealed partial class RouteOnceDispatchTests
    {
        [Test]
        public async Task PersistedItemsOfInterleavedOwnersAreRestoredInOneCallPerOwnerAsync()
        {
            using var harness = new Harness();

            (IStoredMonitoredItem[] stored, IMonitoredItem[] items) = await harness.RestoreAsync(
                harness.B.Node("b1"),
                harness.A.Node("a1"),
                harness.A.Node(Harness.Unknown),
                harness.B.Node("b2"),
                harness.A.Node("a2")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(harness.A.Calls("Restore"), Is.EqualTo(new[] { new[] { 1, 4 } }));
                Assert.That(harness.B.Calls("Restore"), Is.EqualTo(new[] { new[] { 0, 3 } }));
                Assert.That(harness.C.Calls("Restore"), Is.Empty);
                harness.AssertOwnOperationsOnly();
                Assert.That(harness.A.Restored, Is.EqualTo(new[] { items[1], items[4] }));
                Assert.That(harness.B.Restored, Is.EqualTo(new[] { items[0], items[3] }));
                Assert.That(stored.Select(item => item.IsRestored), Is.All.True);
                AssertWithoutNode(items[2]);
            });
        }

        [Test]
        public async Task RestoreKeepsTheOtherItemsWhenAnItemIsDroppedOrLeftAloneAsync()
        {
            using var harness = new Harness();
            harness.A.FailAt = "a-dropped";

            (IStoredMonitoredItem[] stored, IMonitoredItem[] items) = await harness.RestoreAsync(
                harness.A.Node("a1"),
                harness.A.Node("a-dropped"),
                harness.A.Node(Harness.LeftAlone)).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(harness.A.Restored, Is.EqualTo(new[] { items[0] }));
                Assert.That(items[1], Is.Null);
                AssertWithoutNode(items[2]);
                Assert.That(stored.Select(item => item.IsRestored), Is.All.True);
            });
        }

        /// <summary>
        /// The restore of the subscription is given up as a whole, so that its persisted queues
        /// are kept for the next attempt; the items restored until then are left to the caller.
        /// </summary>
        [Test]
        public void ExceptionOfAnOwnerAbortsTheRestoreAfterTheOtherOwnersFinished()
        {
            using var harness = new Harness();
            harness.A.Failure = new ServiceResultException(StatusCodes.BadServerNotConnected);

            Assert.That(
                () => harness.RestoreAsync(
                    harness.A.Node("a1"),
                    harness.B.Node("b1"),
                    harness.A.Node("a2")),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property("StatusCode").EqualTo((StatusCode)StatusCodes.BadServerNotConnected));
            Assert.That(harness.B.Restored, Has.Count.EqualTo(1));
        }

        /// <summary>
        /// An item dropped without a reason would disappear unnoticed, so the reason is required.
        /// </summary>
        [Test]
        public void RestoreRefusesToDropAnItemWithoutAnError()
        {
            using var harness = new Harness();
            harness.A.FailAt = "a-dropped";
            harness.A.RestoreError = null;

            Assert.That(
                () => harness.RestoreAsync(harness.A.Node("a-dropped")),
                Throws.ArgumentNullException.With.Property("ParamName").EqualTo("error"));
        }

        private static void AssertWithoutNode(IMonitoredItem item)
        {
            Assert.That(item, Is.InstanceOf<IMonitoredItemGenerationBinding>());
            Assert.That(((IMonitoredItemGenerationBinding)item).IsSourceUnavailable, Is.True);
        }

        private sealed partial class Harness
        {
            public async Task<(IStoredMonitoredItem[] Stored, IMonitoredItem[] Items)> RestoreAsync(
                params NodeId[] nodeIds)
            {
                m_server.Setup(s => s.IsRunning).Returns(false);
                A.SetupRestore();
                B.SetupRestore();
                C.SetupRestore();
                IStoredMonitoredItem[] stored = nodeIds.Select((nodeId, index) => new StoredMonitoredItem
                {
                    SubscriptionId = 1,
                    Id = (uint)index + 1,
                    TypeMask = MonitoredItemTypeMask.DataChange,
                    NodeId = nodeId,
                    AttributeId = Attributes.Value,
                    DiagnosticsMasks = DiagnosticsMasks.None,
                    TimestampsToReturn = TimestampsToReturn.Both,
                    ClientHandle = (uint)index + 1,
                    MonitoringMode = MonitoringMode.Reporting,
                    SamplingInterval = 1000,
                    QueueSize = 1,
                    DiscardOldest = true,
                    SourceSamplingInterval = 1000,
                    LastValue = new DataValue(new Variant(1), StatusCodes.Good),
                    LastError = ServiceResult.Good
                }).ToArray<IStoredMonitoredItem>();
                var items = new IMonitoredItem[stored.Length];
                await Master.RestoreMonitoredItemsAsync(
                    stored, items, new Mock<IUserIdentity>().Object, CancellationToken.None).ConfigureAwait(false);
                return (stored, items);
            }
        }

        private sealed partial class FakeOwner
        {
            /// <summary>
            /// The items the owner restored.
            /// </summary>
            public List<IMonitoredItem> Restored { get; } = [];

            /// <summary>
            /// The error the owner drops an item with.
            /// </summary>
            public ServiceResult? RestoreError { get; set; } = StatusCodes.BadMonitoredItemFilterUnsupported;

            public void SetupRestore()
            {
                m_mock.Setup(m => m.RestoreMonitoredItemsAsync(
                        It.IsAny<ReadOnlyMemory<MonitoredItemRestoreOperation>>(),
                        It.IsAny<IUserIdentity>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((ReadOnlyMemory<MonitoredItemRestoreOperation> operations, IUserIdentity _,
                        CancellationToken _) => new ValueTask(RestoreAsync(operations.ToArray())));
            }

            private async Task RestoreAsync(MonitoredItemRestoreOperation[] operations)
            {
                await EnterAsync(
                    "Restore",
                    [.. operations.Select(o => o.Index)],
                    operations.Select(o => o.Handle.NodeId)).ConfigureAwait(false);
                foreach (MonitoredItemRestoreOperation operation in operations)
                {
                    string name = Name(operation.StoredItem.NodeId);
                    if (name.Equals(FailAt, StringComparison.Ordinal))
                    {
                        operation.SetError(RestoreError!);
                    }
                    else if (!name.Equals(Harness.LeftAlone, StringComparison.Ordinal))
                    {
                        IMonitoredItem item = new Mock<IMonitoredItem>().Object;
                        Restored.Add(item);
                        operation.SetMonitoredItem(item);
                    }
                }
            }
        }
    }
}
