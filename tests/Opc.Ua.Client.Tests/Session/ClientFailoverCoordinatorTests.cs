// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.Client.Tests.ManagedSession
{
    /// <summary>
    /// Tests for <see cref="ClientFailoverCoordinator"/>.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("ClientRedundancy")]
    public sealed class ClientFailoverCoordinatorTests
    {
        [Test]
        public async Task TransferActiveSubscriptionsUsesDiagnosticsAndTransferServiceAsync()
        {
            var sessionId = new NodeId(42);
            Mock<ISession> session = CreateSession("operator");
            SetupDiagnostics(session, sessionId, "active-client", [11u, 12u]);
            ArrayOf<uint> transferredIds = [];
            session.Setup(s => s.TransferSubscriptionsAsync(
                    null,
                    It.IsAny<ArrayOf<uint>>(),
                    true,
                    It.IsAny<CancellationToken>()))
                .Callback<RequestHeader?, ArrayOf<uint>, bool, CancellationToken>(
                    (_, ids, _, _) => transferredIds = ids)
                .ReturnsAsync(new TransferSubscriptionsResponse
                {
                    Results =
                    [
                        new TransferResult { StatusCode = StatusCodes.Good },
                        new TransferResult { StatusCode = StatusCodes.Good }
                    ],
                    DiagnosticInfos = []
                });

            var coordinator = new ClientFailoverCoordinator();
            ArrayOf<TransferResult> results = await coordinator
                .TransferActiveSubscriptionsAsync(
                    session.Object,
                    new ClientRedundancyTransferOptions
                    {
                        ActiveSessionName = "active-client",
                        ActiveUserDisplayName = "operator",
                        SendInitialValues = true
                    })
                .ConfigureAwait(false);

            Assert.That(results, Has.Count.EqualTo(2));
            Assert.That(transferredIds, Is.EqualTo(new uint[] { 11, 12 }));
        }

        [Test]
        public async Task TransferActiveSubscriptionsBindsPreparedSubscriptionsThroughTheSessionAsync()
        {
            var sessionId = new NodeId(42);
            Mock<ISession> session = CreateSession("operator");
            SetupDiagnostics(session, sessionId, "active-client", [11u, 12u]);
            using var prepared = new Subscription(Opc.Ua.Tests.NUnitTelemetryContext.Create())
            {
                TransferId = 11u
            };
            session.SetupGet(s => s.Subscriptions).Returns([prepared]);
            SubscriptionCollection? transferredTemplates = null;
            session.Setup(s => s.TransferSubscriptionsAsync(
                    It.IsAny<SubscriptionCollection>(), true, It.IsAny<CancellationToken>()))
                .Callback<SubscriptionCollection, bool, CancellationToken>((templates, _, _) =>
                    transferredTemplates = templates)
                .ReturnsAsync(false);
            ArrayOf<uint> rawIds = [];
            session.Setup(s => s.TransferSubscriptionsAsync(
                    null, It.IsAny<ArrayOf<uint>>(), true, It.IsAny<CancellationToken>()))
                .Callback<RequestHeader?, ArrayOf<uint>, bool, CancellationToken>((_, ids, _, _) => rawIds = ids)
                .ReturnsAsync(new TransferSubscriptionsResponse
                {
                    Results = [new TransferResult { StatusCode = StatusCodes.Good }],
                    DiagnosticInfos = []
                });

            ArrayOf<TransferResult> results = await new ClientFailoverCoordinator()
                .TransferActiveSubscriptionsAsync(
                    session.Object,
                    new ClientRedundancyTransferOptions { ActiveSessionName = "active-client" })
                .ConfigureAwait(false);

            Assert.That(transferredTemplates, Is.Not.Null);
            Assert.That(transferredTemplates!, Has.Count.EqualTo(1));
            Assert.That(transferredTemplates![0], Is.SameAs(prepared));
            Assert.That(rawIds, Is.EqualTo(new uint[] { 12 }));
            Assert.That(results, Has.Count.EqualTo(2));
            // The mocked session did not bind the template, so it is reported as not transferred.
            Assert.That(StatusCode.IsBad(results[0].StatusCode), Is.True);
            Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task NameBasedTakeoverExcludesBackupSessionAsync(bool backupFirst)
        {
            var backupId = new NodeId(41u);
            var activeId = new NodeId(42u);
            Mock<ISession> session = CreateSession("operator");
            session.SetupGet(value => value.SessionId).Returns(backupId);
            var backup = new ExtensionObject(new SessionDiagnosticsDataType
            {
                SessionId = backupId,
                SessionName = "replica"
            });
            var active = new ExtensionObject(new SessionDiagnosticsDataType
            {
                SessionId = activeId,
                SessionName = "replica"
            });
            ArrayOf<ExtensionObject> sessions = backupFirst ? [backup, active] : [active, backup];
            SetupRead(
                session,
                VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray,
                new DataValue(Variant.From(sessions)));
            ArrayOf<ExtensionObject> subscriptions =
            [
                new ExtensionObject(new SubscriptionDiagnosticsDataType
                {
                    SessionId = backupId,
                    SubscriptionId = 99u
                }),
                new ExtensionObject(new SubscriptionDiagnosticsDataType
                {
                    SessionId = activeId,
                    SubscriptionId = 11u
                })
            ];
            SetupRead(
                session,
                VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray,
                new DataValue(Variant.From(subscriptions)));
            ArrayOf<uint> transferred = [];
            session.Setup(value => value.TransferSubscriptionsAsync(
                    null, It.IsAny<ArrayOf<uint>>(), true, It.IsAny<CancellationToken>()))
                .Callback<RequestHeader?, ArrayOf<uint>, bool, CancellationToken>(
                    (_, ids, _, _) => transferred = ids)
                .ReturnsAsync(new TransferSubscriptionsResponse
                {
                    Results = [new TransferResult
                    {
                        StatusCode = StatusCodes.Good,
                        AvailableSequenceNumbers = [7u]
                    }]
                });

            var coordinator = new ClientFailoverCoordinator();
            ArrayOf<TransferResult> result = await coordinator.TransferActiveSubscriptionsAsync(
                session.Object,
                new ClientRedundancyTransferOptions { ActiveSessionName = "replica" })
                .ConfigureAwait(false);

            uint[] expectedIds = [11u];
            uint[] expectedSequences = [7u];
            Assert.That(transferred, Is.EqualTo(expectedIds));
            Assert.That(result, Has.Count.EqualTo(1));
            Assert.That(result[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result[0].AvailableSequenceNumbers, Is.EqualTo(expectedSequences));
        }

        [Test]
        public void NameBasedTakeoverRejectsAmbiguousSessionsBeforeTransfer()
        {
            Mock<ISession> session = CreateSession("operator");
            SetupDiagnostics(session, new NodeId(42u), "replica", [11u]);
            ArrayOf<ExtensionObject> sessions =
            [
                new ExtensionObject(new SessionDiagnosticsDataType
                {
                    SessionId = new NodeId(42u),
                    SessionName = "replica"
                }),
                new ExtensionObject(new SessionDiagnosticsDataType
                {
                    SessionId = new NodeId(43u),
                    SessionName = "replica"
                })
            ];
            SetupRead(
                session,
                VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray,
                new DataValue(Variant.From(sessions)));
            session.Setup(value => value.TransferSubscriptionsAsync(
                    null, It.IsAny<ArrayOf<uint>>(), true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TransferSubscriptionsResponse
                {
                    Results = [new TransferResult { StatusCode = StatusCodes.Good }]
                });

            var coordinator = new ClientFailoverCoordinator();
            Assert.That(
                async () => await coordinator.TransferActiveSubscriptionsAsync(
                    session.Object,
                    new ClientRedundancyTransferOptions { ActiveSessionName = "replica" })
                    .ConfigureAwait(false),
                Throws.TypeOf<InvalidOperationException>().With.Message.Contains("ActiveSessionId"));
            session.Verify(value => value.TransferSubscriptionsAsync(
                It.IsAny<RequestHeader>(),
                It.IsAny<ArrayOf<uint>>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task NameBasedTakeoverDoesNotDiscoverBackupSubscriptionsAsync()
        {
            var backupId = new NodeId(41u);
            Mock<ISession> session = CreateSession("operator");
            session.SetupGet(value => value.SessionId).Returns(backupId);
            SetupDiagnostics(session, backupId, "replica", [99u]);

            var coordinator = new ClientFailoverCoordinator();
            ArrayOf<uint> ids = await coordinator.DiscoverActiveSubscriptionIdsAsync(
                session.Object,
                new ClientRedundancyTransferOptions { ActiveSessionName = "replica" })
                .ConfigureAwait(false);

            Assert.That(ids, Is.Empty);
            session.Verify(value => value.ReadAsync(
                It.IsAny<RequestHeader>(),
                It.IsAny<double>(),
                It.IsAny<TimestampsToReturn>(),
                It.Is<ArrayOf<ReadValueId>>(nodes => nodes[0].NodeId ==
                    VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task ExplicitActiveSessionIdBypassesNameDiscoveryAsync()
        {
            var activeId = new NodeId(42u);
            Mock<ISession> session = CreateSession("operator");
            SetupDiagnostics(session, activeId, "replica", [11u, 12u]);

            var coordinator = new ClientFailoverCoordinator();
            ArrayOf<uint> ids = await coordinator.DiscoverActiveSubscriptionIdsAsync(
                session.Object,
                new ClientRedundancyTransferOptions
                {
                    ActiveSessionId = activeId,
                    ActiveSessionName = "replica"
                }).ConfigureAwait(false);

            uint[] expectedIds = [11u, 12u];
            Assert.That(ids, Is.EqualTo(expectedIds));
            session.Verify(value => value.ReadAsync(
                It.IsAny<RequestHeader>(),
                It.IsAny<double>(),
                It.IsAny<TimestampsToReturn>(),
                It.Is<ArrayOf<ReadValueId>>(nodes => nodes[0].NodeId ==
                    VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task TransferActiveSubscriptionsRejectsDifferentUser()
        {
            Mock<ISession> session = CreateSession("backup-user");
            var coordinator = new ClientFailoverCoordinator();

            await Assert.ThrowsAsync<UnauthorizedAccessException>(
                async () => await coordinator.TransferActiveSubscriptionsAsync(
                    session.Object,
                    new ClientRedundancyTransferOptions
                    {
                        ActiveUserDisplayName = "active-user",
                        ActiveSessionName = "active-client"
                    }).ConfigureAwait(false));
        }

        [Test]
        public async Task DiscoverActiveSubscriptionIdsReturnsEmptyWhenSessionNameIsUnknownAsync()
        {
            Mock<ISession> session = CreateSession("operator");
            SetupRead(
                session,
                VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray,
                new DataValue(new Variant(new ArrayOf<ExtensionObject>()), StatusCodes.Good));

            var coordinator = new ClientFailoverCoordinator();
            ArrayOf<uint> ids = await coordinator
                .DiscoverActiveSubscriptionIdsAsync(
                    session.Object,
                    new ClientRedundancyTransferOptions
                    {
                        ActiveSessionName = "missing"
                    })
                .ConfigureAwait(false);

            Assert.That(ids, Is.Empty);
            session.Verify(s => s.TransferSubscriptionsAsync(
                It.IsAny<RequestHeader>(),
                It.IsAny<ArrayOf<uint>>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Failover extracts the active session's subscription IDs from diagnostics captured in explicit mode.
        /// </summary>
        [Test]
        public async Task ExplicitDiagnosticsDoNotSilentlySkipActiveSubscriptionsAsync()
        {
            await using SessionMock owner = SessionMock.Create();
            owner.SetConnected();
            await using var coordinator = new ComplexTypeCoordinator(owner,
                new LazyComplexTypeOptions { Delivery = ComplexTypeDelivery.Explicit }, TimeProvider.System);
            var id = new NodeId(42);
            ArrayOf<SubscriptionDiagnosticsDataType> entries =
                [new SubscriptionDiagnosticsDataType { SessionId = id, SubscriptionId = 12 }];
            using var encoder = new BinaryEncoder(owner.MessageContext);
            encoder.WriteVariant(null, Variant.FromStructure(entries));
            using var decoder = new BinaryDecoder(encoder.CloseAndReturnBuffer()!,
                coordinator.Origin.Create(owner.MessageContext));
            Mock<ISession> session = CreateSession("operator");
            SetupRead(session, VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray,
                new DataValue(decoder.ReadVariant(null)));
            var failover = new ClientFailoverCoordinator();
            ArrayOf<uint> ids = await failover.DiscoverActiveSubscriptionIdsAsync(
                session.Object, new ClientRedundancyTransferOptions { ActiveSessionId = id }).ConfigureAwait(false);
            Assert.That(ids.Count, Is.EqualTo(1));
            Assert.That(ids[0], Is.EqualTo(12));
        }

        [Test]
        public async Task TransferActiveSubscriptionsReturnsEmptyWhenSubscriptionDiagnosticsAreUnavailableAsync()
        {
            var sessionId = new NodeId(42);
            Mock<ISession> session = CreateSession("operator");
            ArrayOf<ExtensionObject> sessions =
            [
                new ExtensionObject(new SessionDiagnosticsDataType
                {
                    SessionId = sessionId,
                    SessionName = "active-client"
                })
            ];
            SetupRead(
                session,
                VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray,
                new DataValue(new Variant(sessions), StatusCodes.Good));
            SetupRead(
                session,
                VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray,
                new DataValue(new Variant(new ArrayOf<ExtensionObject>()), StatusCodes.Good));

            var coordinator = new ClientFailoverCoordinator();
            ArrayOf<TransferResult> results = await coordinator
                .TransferActiveSubscriptionsAsync(
                    session.Object,
                    new ClientRedundancyTransferOptions
                    {
                        ActiveSessionName = "active-client"
                    })
                .ConfigureAwait(false);

            Assert.That(results, Is.Empty);
        }

        [Test]
        public void DiscoverActiveSubscriptionIdsRejectsNullArguments()
        {
            var coordinator = new ClientFailoverCoordinator();
            Mock<ISession> session = CreateSession("operator");

            Assert.That(
                async () => await coordinator
                    .DiscoverActiveSubscriptionIdsAsync(null!, new ClientRedundancyTransferOptions())
                    .ConfigureAwait(false),
                Throws.ArgumentNullException);
            Assert.That(
                async () => await coordinator
                    .DiscoverActiveSubscriptionIdsAsync(session.Object, null!)
                    .ConfigureAwait(false),
                Throws.ArgumentNullException);
        }

        private static Mock<ISession> CreateSession(string displayName)
        {
            var session = new Mock<ISession>();
            session.SetupGet(s => s.Identity)
                .Returns(new UserIdentity { DisplayName = displayName });
            return session;
        }

        private static void SetupDiagnostics(
            Mock<ISession> session,
            NodeId sessionId,
            string sessionName,
            uint[] subscriptionIds)
        {
            ArrayOf<ExtensionObject> sessions =
            [
                new ExtensionObject(new SessionDiagnosticsDataType
                {
                    SessionId = sessionId,
                    SessionName = sessionName
                })
            ];
            var subscriptions = new ArrayOf<ExtensionObject>();
            foreach (uint subscriptionId in subscriptionIds)
            {
                subscriptions = subscriptions.AddItem(
                    new ExtensionObject(new SubscriptionDiagnosticsDataType
                    {
                        SessionId = sessionId,
                        SubscriptionId = subscriptionId
                    }));
            }

            SetupRead(
                session,
                VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray,
                new DataValue(new Variant(sessions), StatusCodes.Good));
            SetupRead(
                session,
                VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray,
                new DataValue(new Variant(subscriptions), StatusCodes.Good));
        }

        private static void SetupRead(
            Mock<ISession> session,
            NodeId nodeId,
            DataValue value)
        {
            session.Setup(s => s.ReadAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<double>(),
                    It.IsAny<TimestampsToReturn>(),
                    It.Is<ArrayOf<ReadValueId>>(r => r.Count == 1 && r[0].NodeId == nodeId),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReadResponse
                {
                    Results = [value],
                    DiagnosticInfos = []
                });
        }
    }
}
