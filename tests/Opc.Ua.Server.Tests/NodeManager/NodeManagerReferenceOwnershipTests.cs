// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    [TestFixture]
    [NonParallelizable]
    public sealed class NodeManagerReferenceOwnershipTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task ReferenceMutationReportsOwnershipForEachDirection(bool inverse)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var namespaces = new NamespaceTable();
            var server = new Mock<IServerInternal>();
            server.SetupGet(value => value.Telemetry).Returns(telemetry);
            server.SetupGet(value => value.NamespaceUris).Returns(namespaces);
            server.SetupGet(value => value.ServerUris).Returns(new StringTable());
            server.SetupGet(value => value.TypeTree).Returns(new TypeTable(namespaces));
            server.SetupGet(value => value.Factory).Returns(EncodeableFactory.Create());
            server.SetupGet(value => value.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
            using var queues = new MonitoredItemQueueFactory(telemetry);
            server.SetupGet(value => value.MonitoredItemQueueFactory).Returns(queues);
            using var manager = new ReferenceNodeManager(server.Object);
            var source = new BaseObjectState(null)
            {
                NodeId = new NodeId("Source", manager.NamespaceIndexes[0]),
                BrowseName = new QualifiedName("Source", manager.NamespaceIndexes[0])
            };
            await manager.RegisterAsync(source).ConfigureAwait(false);
            var target = new NodeId("Peer", manager.NamespaceIndexes[0]);
            var item = new AddReferencesItem
            {
                SourceNodeId = source.NodeId,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                IsForward = !inverse,
                TargetNodeId = target
            };
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.AddReferences, RequestLifetime.None);

            ServiceResult first = await manager.AddReferenceAsync(context, item).ConfigureAwait(false);
            ServiceResult duplicate = await manager.AddReferenceAsync(context, item).ConfigureAwait(false);
            item.IsForward = inverse;
            ServiceResult opposite = await manager.AddReferenceAsync(context, item).ConfigureAwait(false);

            Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(duplicate.StatusCode, Is.EqualTo(StatusCodes.BadDuplicateReferenceNotAllowed));
            Assert.That(opposite.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(source.ReferenceExists(item.ReferenceTypeId, inverse, target), Is.True);
            Assert.That(source.ReferenceExists(item.ReferenceTypeId, !inverse, target), Is.True);

            ServiceResult removed = await manager.DeleteReferenceAsync(context, new DeleteReferencesItem
            {
                SourceNodeId = source.NodeId,
                ReferenceTypeId = item.ReferenceTypeId,
                IsForward = !inverse,
                TargetNodeId = target,
                DeleteBidirectional = false
            }).ConfigureAwait(false);

            Assert.That(removed.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(source.ReferenceExists(item.ReferenceTypeId, inverse, target), Is.False);
            Assert.That(source.ReferenceExists(item.ReferenceTypeId, !inverse, target), Is.True);
        }

        private sealed class ReferenceNodeManager : AsyncCustomNodeManager
        {
            public ReferenceNodeManager(IServerInternal server)
                : base(server.AsNodeProviderContext(), server.Telemetry.CreateLogger<ReferenceNodeManager>(),
                    "urn:test:reference-ownership")
            {
            }

            public async ValueTask RegisterAsync(NodeState node)
            {
                await AddressSpace.AddNodeAsync(node).ConfigureAwait(false);
            }
        }
    }
}
