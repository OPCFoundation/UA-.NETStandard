// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Authorization of the annotation history read of an AnnotationCount monitored item. The read
    /// runs in the background, so it has to apply the checks of the subscriber itself.
    /// </summary>
    [TestFixture]
    [Category("SecurityRegression")]
    public sealed class AnnotationCountAuthorizationTests
    {
        private static readonly DateTimeUtc s_start = new(2024, 1, 1, 0, 0, 0);

        private MonitoredItemQueueFactory m_queues = null!;
        private HistorianNodeManager m_manager = null!;
        private BaseDataVariableState m_node = null!;
        private EndpointDescription m_endpoint = null!;
        private IMonitoredItem m_item = null!;
        private Opc.Ua.Server.Session m_session = null!;
        private Action m_duringRead = null!;
        private bool m_historizing;
        private int m_reads;

        [SetUp]
        public async Task SetUpAsync()
        {
            m_reads = 0;
            m_historizing = true;
            m_duringRead = () => { };
            var provider = new Mock<IHistorianProvider>();
            provider.Setup(value => value.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<bool>(m_historizing));
            provider.As<IHistorianAnnotationProvider>()
                .Setup(value => value.ReadAnnotationsAsync(
                    It.IsAny<HistorianOperationContext>(),
                    It.IsAny<HistorianAnnotationReadRequest>(),
                    It.IsAny<HistorianResumeToken>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    m_reads++;
                    m_duringRead();
                    return new ValueTask<HistorianPage<Annotation>>(
                        new HistorianPage<Annotation>([new Annotation { AnnotationTime = s_start }]));
                });

            Mock<IServerInternal> server = DeterministicServerMock.Create(out m_queues);
            m_manager = new HistorianNodeManager(server.Object, provider.Object);
            m_node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("Annotated", m_manager.NamespaceIndex),
                BrowseName = new QualifiedName("Annotated", m_manager.NamespaceIndex),
                DataType = DataTypeIds.Int32,
                AccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead,
                UserAccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead,
                Value = 42
            };
            await m_manager.AddNodeAsync(m_manager.SystemContext, NodeId.Null, m_node).ConfigureAwait(false);
            Mock.Get(server.Object.NodeManager)
                .Setup(value => value.GetManagerHandleAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns<NodeId, CancellationToken>((id, _) =>
                    new ValueTask<(NodeHandle? Handle, IAsyncNodeManager? Manager)>(
                        id == m_node.NodeId ? (new NodeHandle(id, m_node), m_manager) : (null, null)));

            m_endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.Sign };
            var identity = new Mock<IUserIdentity>();
            identity.SetupGet(value => value.GrantedRoleIds).Returns([ObjectIds.WellKnownRole_Anonymous]);
            m_session = RuntimeSessions.Create(identity.Object, new NodeId(1, 1), m_endpoint);
            var item = new Mock<IMonitoredItem>();
            item.SetupGet(value => value.Session).Returns(m_session);
            item.SetupGet(value => value.EffectiveIdentity).Returns(identity.Object);
            m_item = item.Object;
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            await m_manager.DisposeAsync().ConfigureAwait(false);
            m_session.Dispose();
            m_queues.Dispose();
        }

        /// <summary>
        /// A node that requires encryption supplies annotations to an encrypted channel only.
        /// </summary>
        [Test]
        public async Task EncryptedChannelReadsAnnotationsOfRestrictedNodeAsync()
        {
            m_node.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
            m_endpoint.SecurityMode = MessageSecurityMode.SignAndEncrypt;

            AnnotationTimestamps annotations = await ReadAsync().ConfigureAwait(false);

            Assert.That(annotations.InRange, Is.EqualTo(new[] { s_start }));
        }

        /// <summary>
        /// A channel without encryption is denied before the historian is asked.
        /// </summary>
        [Test]
        public async Task SignedChannelOfUnrestrictedNodeIsDeniedOnceNodeRequiresEncryptionAsync()
        {
            Assert.That((await ReadAsync().ConfigureAwait(false)).InRange, Has.Count.EqualTo(1));
            m_node.AccessRestrictions = AccessRestrictionType.EncryptionRequired;

            ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(ReadAsync).ConfigureAwait(false);

            Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));
            Assert.That(m_reads, Is.EqualTo(1));
        }

        /// <summary>
        /// A restriction that is added while the historian reads applies to the result.
        /// </summary>
        [Test]
        public async Task RestrictionAddedDuringReadDeniesResultAsync()
        {
            m_duringRead = () => m_node.AccessRestrictions = AccessRestrictionType.EncryptionRequired;

            ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(ReadAsync).ConfigureAwait(false);

            Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));
            Assert.That(m_reads, Is.EqualTo(1));
        }

        /// <summary>
        /// A user who may not read the history is denied.
        /// </summary>
        [Test]
        public async Task UserWithoutHistoryAccessIsDeniedAsync()
        {
            m_node.UserAccessLevel = AccessLevels.CurrentRead;

            ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(ReadAsync).ConfigureAwait(false);

            Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(m_reads, Is.Zero);
        }

        /// <summary>
        /// A node whose Value is no longer readable is denied, with and without annotation history.
        /// </summary>
        [Test]
        public async Task NodeWithoutCurrentReadIsDeniedAsync([Values] bool historizing)
        {
            m_historizing = historizing;
            m_node.AccessLevel = AccessLevels.HistoryRead;

            ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(ReadAsync)
                .ConfigureAwait(false);

            Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));
            Assert.That(m_reads, Is.Zero);
        }

        /// <summary>
        /// A user who may read the history only is denied, with and without annotation history.
        /// </summary>
        [Test]
        public async Task UserWithoutCurrentReadIsDeniedAsync([Values] bool historizing)
        {
            m_historizing = historizing;
            m_node.UserAccessLevel = AccessLevels.HistoryRead;

            ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(ReadAsync)
                .ConfigureAwait(false);

            Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(m_reads, Is.Zero);
        }

        /// <summary>
        /// Read access that is revoked while the historian reads applies to the result.
        /// </summary>
        [Test]
        public async Task CurrentReadRevokedDuringReadDeniesResultAsync()
        {
            m_duringRead = () => m_node.UserAccessLevel = AccessLevels.HistoryRead;

            ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(ReadAsync)
                .ConfigureAwait(false);

            Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(m_reads, Is.EqualTo(1));
        }

        /// <summary>
        /// A callback that fails denies access, also when it leaves the access level unchanged.
        /// </summary>
        [Test]
        public async Task FailedUserAccessLevelCallbackIsDeniedAsync([Values] bool historizing)
        {
            m_historizing = historizing;
            m_node.OnReadUserAccessLevel =
                (ISystemContext _, NodeState _, ref byte _) => StatusCodes.BadUserAccessDenied;

            ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(ReadAsync)
                .ConfigureAwait(false);

            Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(m_reads, Is.Zero);
        }

        /// <summary>
        /// Grants that a role change invalidated are not used when they cannot be refreshed.
        /// </summary>
        [Test]
        public async Task StaleIdentityThatCannotBeRefreshedIsDeniedAsync()
        {
            m_session.MarkIdentityStale();

            ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(ReadAsync)
                .ConfigureAwait(false);

            Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(m_reads, Is.Zero);
        }

        /// <summary>
        /// A node without annotation history has no annotations for a reader of its Value, who
        /// needs no access to a history.
        /// </summary>
        [TestCase(AccessLevels.CurrentRead)]
        [TestCase(AccessLevels.CurrentRead | AccessLevels.HistoryRead)]
        public async Task NodeWithoutHistoryHasNoAnnotationsForValueReaderAsync(byte accessLevel)
        {
            m_historizing = false;
            m_node.AccessLevel = accessLevel;
            m_node.UserAccessLevel = AccessLevels.CurrentRead;

            Assert.That((await ReadAsync().ConfigureAwait(false)).InRange, Is.Empty);
            Assert.That(m_reads, Is.Zero);
        }

        /// <summary>
        /// The Value of a node without annotation history is protected as well.
        /// </summary>
        [TestCase(AccessLevels.CurrentRead)]
        [TestCase(AccessLevels.CurrentRead | AccessLevels.HistoryRead)]
        public async Task SignedChannelOfRestrictedNodeWithoutHistoryIsDeniedAsync(byte accessLevel)
        {
            m_historizing = false;
            m_node.AccessLevel = accessLevel;
            m_node.AccessRestrictions = AccessRestrictionType.EncryptionRequired;

            ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(ReadAsync)
                .ConfigureAwait(false);

            Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));
        }

        private Task<AnnotationTimestamps> ReadAsync()
        {
            return ((IAnnotationTimestampSource)m_manager).ReadAnnotationTimestampsAsync(
                m_item,
                new NodeHandle(m_node.NodeId, m_node),
                s_start,
                s_start.AddMilliseconds(1000),
                readBefore: false,
                readAfter: false,
                CancellationToken.None).AsTask();
        }

        private sealed class HistorianNodeManager(IServerInternal server, IHistorianProvider provider)
            : TestableAsyncCustomNodeManager(
                server,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                false,
                NullLogger.Instance,
                DeterministicServerMock.TestNamespaceUri)
        {
            protected override IHistorianProvider? GetHistorianProvider(NodeState node)
            {
                return provider;
            }
        }
    }
}
