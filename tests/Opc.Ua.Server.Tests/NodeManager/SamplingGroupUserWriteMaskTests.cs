// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that a sampled UserWriteMask takes the role permissions of the subscriber
    /// into account, like a Read of the attribute.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("SamplingGroup")]
    [NonParallelizable]
    public sealed class SamplingGroupUserWriteMaskTests
    {
        [TestCase(true, TestName = "Sampling loop restricts the UserWriteMask")]
        [TestCase(false, TestName = "Initial sample restricts the UserWriteMask")]
        public async Task SampledUserWriteMaskIsRestrictedAsync(bool initialValueQueued)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using MonitoredItemQueueFactory queueLease = queues;
            var owner = new TestNodeManager(
                server.Object.AsNodeProviderContext(),
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                NullLogger.Instance,
                DeterministicServerMock.TestNamespaceUri);
            await using ConfiguredAsyncDisposable ownerLease = owner.ConfigureAwait(false);

            var identity = new Mock<IUserIdentity>();
            identity.SetupGet(value => value.GrantedRoleIds).Returns([ObjectIds.WellKnownRole_Anonymous]);
            identity.SetupGet(value => value.TokenHandler).Returns(new AnonymousIdentityTokenHandler());
            using Opc.Ua.Server.Session session = TestSessions.Create(
                server.Object,
                identity.Object,
                sessionId: new NodeId(1),
                endpoint: new EndpointDescription
                {
                    EndpointUrl = "opc.tcp://localhost:4840/sampling",
                    SecurityMode = MessageSecurityMode.SignAndEncrypt
                },
                secureChannelId: "sample-channel");

            const AttributeWriteMask mask = AttributeWriteMask.DisplayName | AttributeWriteMask.Historizing;
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("Sampled", owner.NamespaceIndex),
                BrowseName = new QualifiedName("Sampled", owner.NamespaceIndex),
                DataType = DataTypeIds.Int32,
                WriteMask = mask,
                UserWriteMask = mask,
                RolePermissions =
                [
                    new RolePermissionType
                    {
                        RoleId = ObjectIds.WellKnownRole_Anonymous,
                        Permissions = (uint)(PermissionType.Browse |
                            PermissionType.Read |
                            PermissionType.WriteHistorizing)
                    }
                ]
            };
            await owner.AddressSpace.AddNodeAsync(node).ConfigureAwait(false);
            // the role permission check resolves the node through the master node manager.
            Mock.Get(server.Object.NodeManager)
                .Setup(value => value.GetManagerHandleAsync(node.NodeId, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<(NodeHandle?, IAsyncNodeManager?)>((new NodeHandle(node.NodeId, node), owner)));

            var sampled = new TaskCompletionSource<DataValue>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new Mock<ISampledDataChangeMonitoredItem>();
            item.SetupGet(m => m.Id).Returns(1u);
            item.SetupGet(m => m.MonitoredItemType).Returns(MonitoredItemTypeMask.DataChange);
            item.SetupGet(m => m.MonitoringMode).Returns(MonitoringMode.Reporting);
            item.SetupGet(m => m.SamplingInterval).Returns(kInterval);
            item.SetupGet(m => m.Session).Returns(session);
            item.SetupGet(m => m.EffectiveIdentity).Returns(identity.Object);
            item.SetupGet(m => m.ManagerHandle).Returns(new NodeHandle(node.NodeId, node));
            item.SetupGet(m => m.NodeId).Returns(node.NodeId);
            item.SetupGet(m => m.AttributeId).Returns(Attributes.UserWriteMask);
            item.Setup(m => m.GetReadValueId()).Returns(() => new ReadValueId
            {
                NodeId = node.NodeId,
                AttributeId = Attributes.UserWriteMask
            });
            item.Setup(m => m.QueueValue(in It.Ref<DataValue>.IsAny, It.IsAny<ServiceResult?>()))
                .Callback(new QueueValueCallback(
                    (in DataValue value, ServiceResult? _) => sampled.TrySetResult(value)));

            using var context = new OperationContext(
                new RequestHeader(), null!, RequestType.CreateMonitoredItems, RequestLifetime.None, session);
            using var group = new SamplingGroup(
                server.Object,
                owner,
                [new SamplingRateGroup((int)kInterval, (int)kInterval, 4)],
                context,
                kInterval,
                savedOwnerIdentity: identity.Object);
            Assert.That(group.StartMonitoring(
                context, item.Object, identity.Object, initialValueQueued), Is.True);
            group.ApplyChanges();

            DataValue result = await sampled.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That((AttributeWriteMask)result.WrappedValue.GetUInt32(),
                Is.EqualTo(AttributeWriteMask.Historizing));
        }

        private const double kInterval = 100;

        private delegate void QueueValueCallback(in DataValue value, ServiceResult? error);

        private sealed class TestNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            ILogger logger,
            params string[] namespaceUris)
            : AsyncCustomNodeManager(server, configuration, logger, namespaceUris);
    }
}
