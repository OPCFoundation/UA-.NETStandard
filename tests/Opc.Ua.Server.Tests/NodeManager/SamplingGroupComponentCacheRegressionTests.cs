// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that deleting a sampling-group monitored item does not release a component-cache
    /// reference that the item never took.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("SamplingGroup")]
    public sealed class SamplingGroupComponentCacheRegressionTests
    {
        /// <summary>
        /// Verifies the asynchronous node manager keeps a foreign cache reference after a delete.
        /// </summary>
        [Test]
        public async Task DeletingSampledItemKeepsForeignComponentCacheReferenceAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var manager = new AsyncHooks(server.Object))
            {
                await manager.InitializeAsync().ConfigureAwait(false);
                manager.HoldCacheReference();
                IMonitoredItem item = await manager.CreateAsync().ConfigureAwait(false);
                Assert.That(item, Is.Not.Null);

                await manager.DeleteAsync(item).ConfigureAwait(false);

                Assert.That(manager.CachedNode, Is.Not.Null, "the delete released a reference it never took");
            }
        }

        private static OperationContext NewContext(RequestType requestType)
        {
            return new OperationContext(new RequestHeader(), null, requestType, RequestLifetime.None);
        }

        private static MonitoredItemCreateRequest NewRequest(NodeId nodeId)
        {
            return new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value },
                MonitoringMode = MonitoringMode.Disabled,
                RequestedParameters = new MonitoringParameters
                {
                    SamplingInterval = 1000,
                    QueueSize = 1,
                    DiscardOldest = true
                }
            };
        }

        private static BaseDataVariableState NewVariable(ushort namespaceIndex)
        {
            return new BaseDataVariableState(null)
            {
                NodeId = new NodeId(1, namespaceIndex),
                DataType = DataTypeIds.Int32,
                Value = 1,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead
            };
        }

        private sealed class AsyncHooks : AsyncCustomNodeManager
        {
            public AsyncHooks(IServerInternal server)
                : base(
                    server.AsNodeProviderContext(),
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    ValueSamplingPolicy.Always,
                    NullLogger.Instance,
                    "urn:tests:sampling-cache-async")
            {
                m_node = NewVariable(NamespaceIndex);
            }

            public NodeState CachedNode => LookupNodeInComponentCache(SystemContext, Handle())!;

            public async ValueTask InitializeAsync()
            {
                await AddressSpace.AddNodeAsync(m_node).ConfigureAwait(false);
            }

            public void HoldCacheReference()
            {
                AddNodeToComponentCache(SystemContext, Handle(), m_node);
            }

            public async Task<IMonitoredItem> CreateAsync()
            {
                using OperationContext context = NewContext(RequestType.CreateMonitoredItems);
                var errors = new List<ServiceResult> { null! };
                var filterErrors = new List<MonitoringFilterResult> { null! };
                var items = new List<IMonitoredItem> { null! };
                await this.CreateMonitoredItemsAsync(
                    context, 1, 1000, TimestampsToReturn.Both, [NewRequest(m_node.NodeId)],
                    errors, filterErrors, items, false, new MonitoredItemIdFactory()).ConfigureAwait(false);
                return (ServiceResult.IsGood(errors[0]) ? items[0] : null)!;
            }

            public async Task DeleteAsync(IMonitoredItem item)
            {
                using OperationContext context = NewContext(RequestType.DeleteMonitoredItems);
                var errors = new List<ServiceResult> { null! };
                await this.DeleteMonitoredItemsAsync(context, [item], new List<bool> { false }, errors)
                    .ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            }

            private NodeHandle Handle()
            {
                return new NodeHandle { NodeId = m_node.NodeId, Node = m_node, Validated = true };
            }

            private readonly BaseDataVariableState m_node;
        }
    }
}
