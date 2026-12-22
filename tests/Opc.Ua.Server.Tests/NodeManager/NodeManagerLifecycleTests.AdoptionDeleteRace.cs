// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using static Opc.Ua.Server.Tests.NodeManager.LifecycleInspection;

namespace Opc.Ua.Server.Tests.NodeManager
{
    public sealed partial class NodeManagerLifecycleTests
    {
        /// <summary>
        /// A client deletes a data monitored item while a Replace hands it to the replacement
        /// manager. The deletion is not a reconciliation failure, and the replacement keeps no
        /// registration for the deleted item.
        /// </summary>
        [Test]
        public async Task ReplaceCommitsCleanlyWhenItemIsDeletedDuringAdoptionAsync()
        {
            LifecycleResult added = await CommitChangeAsync(
                m_server.NodeManagerLifecycle,
                LifecycleChange.Add(CreateTrackingNodeManagementFactory(kGeneration1Value, _ => { })),
                CancellationToken.None).ConfigureAwait(false);
            NodeManagerRegistration original = RequireRegistration(added.Registrations[0]);

            IServerInternal server = m_server.CurrentInstance;
            ushort ns = (ushort)server.NamespaceUris.GetIndex(kModelNamespaceUri);
            var valueNodeId = new NodeId(kValueNodeId, ns);
            var services = new ServerTestServices(m_server, m_secureChannelContext);
            (uint subscriptionId, uint monitoredItemId) =
                await CreateSubscriptionAndMonitoredItemAsync(
                    services,
                    valueNodeId,
                    clientHandle: 1).ConfigureAwait(false);

            TrackingLifecycleNodeManager? replacementManager = null;
            int deletions = 0;
            IAsyncNodeManagerFactory replacementFactory = CreateTrackingNodeManagementFactory(
                kGeneration2Value,
                manager =>
                {
                    replacementManager = manager;
                    manager.MonitoredItemAttachedCallback = async (item, ct) =>
                    {
                        if (item.Id == monitoredItemId && Interlocked.Increment(ref deletions) == 1)
                        {
                            await DeleteMonitoredItemAsync(services, subscriptionId, monitoredItemId)
                                .ConfigureAwait(false);
                        }
                    };
                });

            LifecycleResult replaced = await CommitChangeAsync(
                Capture(m_server.NodeManagerLifecycle, original),
                LifecycleChange.Replace(original.Slot, replacementFactory),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            NodeManagerRegistration replacement = RequireRegistration(replaced.Registrations[0]);

            Assert.That(deletions, Is.EqualTo(1), "The adoption hook must delete the item once.");
            Assert.That(replaced.CleanupFailure, Is.Null, replaced.CleanupFailure?.ToString());
            Assert.That(
                replacementManager!.HasRegisteredMonitoredItem(monitoredItemId),
                Is.False,
                "The replacement must not keep a registration for the deleted item.");

            await DeleteSubscriptionAsync(services, subscriptionId).ConfigureAwait(false);
            await CommitChangeAsync(
                Capture(m_server.NodeManagerLifecycle, replacement),
                LifecycleChange.Remove(replacement.Slot),
                CancellationToken.None).ConfigureAwait(false);
        }

        private sealed partial class TrackingLifecycleNodeManager
        {
            /// <summary>
            /// Gets or sets a callback run after an existing item attaches to this manager.
            /// </summary>
            public Func<IMonitoredItem, CancellationToken, ValueTask>? MonitoredItemAttachedCallback { get; set; }

            /// <summary>
            /// Gets whether this manager still registers the monitored item.
            /// </summary>
            public bool HasRegisteredMonitoredItem(uint monitoredItemId)
            {
                return MonitoredItems.ContainsKey(monitoredItemId);
            }

            protected override async ValueTask OnMonitoredItemAttachedAsync(
                ServerSystemContext context,
                NodeHandle handle,
                ISampledDataChangeMonitoredItem monitoredItem,
                CancellationToken cancellationToken = default)
            {
                await base.OnMonitoredItemAttachedAsync(context, handle, monitoredItem, cancellationToken)
                    .ConfigureAwait(false);
                if (MonitoredItemAttachedCallback is { } callback)
                {
                    await callback(monitoredItem, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }
}
