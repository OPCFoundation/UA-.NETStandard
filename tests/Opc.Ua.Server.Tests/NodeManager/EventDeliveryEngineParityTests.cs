// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Identity;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that every event entry point delivers through the one event delivery engine
    /// with the same permission semantics: an event reported on the notifier, the public
    /// <see cref="EventManager.ReportEventAsync"/> helper (for items bound to a notifier and
    /// for items that monitor none) and condition refresh.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("SecurityRegression")]
    public sealed class EventDeliveryEngineParityTests
    {
        /// <summary>
        /// The entry points of event delivery.
        /// </summary>
        public enum EntryPoint
        {
            /// <summary>An event reported on the notifier's MonitoredNode2 channel.</summary>
            Notifier,

            /// <summary><see cref="EventManager.ReportEventAsync"/> for items bound to the notifier.</summary>
            EventManager,

            /// <summary><see cref="EventManager.ReportEventAsync"/> for items that monitor no notifier.</summary>
            EventManagerUnbound,

            /// <summary><see cref="EventManager.ReportEventAsync"/> for a mix of bound, unbound and null items.</summary>
            EventManagerMixed,

            /// <summary>Condition refresh of a retained condition.</summary>
            ConditionRefresh
        }

        private static readonly EntryPoint[] s_allEntryPoints =
            [EntryPoint.Notifier, EntryPoint.EventManager, EntryPoint.EventManagerUnbound, EntryPoint.EventManagerMixed, EntryPoint.ConditionRefresh];

        private static readonly EntryPoint[] s_eventEntryPoints =
            [EntryPoint.Notifier, EntryPoint.EventManager, EntryPoint.EventManagerUnbound, EntryPoint.EventManagerMixed];

        private static readonly EntryPoint[] s_notifierEntryPoints =
            [EntryPoint.Notifier, EntryPoint.EventManager, EntryPoint.ConditionRefresh];

        /// <summary>
        /// With every grant in place, each entry point delivers the event to both subscribers.
        /// </summary>
        [Test]
        public async Task GrantedEventReachesEverySubscriberOnEveryEntryPointAsync(
            [ValueSource(nameof(s_allEntryPoints))] EntryPoint entryPoint)
        {
            await using var harness = new EventHarness(entryPoint);
            await harness.InitializeAsync().ConfigureAwait(false);

            await harness.DeliverAsync("granted").ConfigureAwait(false);

            Assert.That(harness.AliceEvents.ToArray(), Is.EqualTo(s_granted));
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(s_granted));
        }

        /// <summary>
        /// A revoked ReceiveEvents role stops only the revoked subscriber, on every entry point.
        /// </summary>
        [Test]
        public async Task RevokedRoleIsDeniedOnEveryEntryPointAsync(
            [ValueSource(nameof(s_allEntryPoints))] EntryPoint entryPoint)
        {
            await using var harness = new EventHarness(entryPoint);
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.SetAliceRole(false);
            await harness.PublishAsync().ConfigureAwait(false);

            await harness.DeliverAsync("after-revocation").ConfigureAwait(false);

            Assert.That(harness.AliceEvents, Is.Empty);
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(s_afterRevocation));
        }

        /// <summary>
        /// A session that no SessionManager created gets no event on any entry point, even when
        /// its identity claims a role that holds ReceiveEvents. The EventManager helper and
        /// condition refresh used to deliver to such a session.
        /// </summary>
        [Test]
        public async Task UnknownSessionIsDeniedOnEveryEntryPointAsync(
            [ValueSource(nameof(s_allEntryPoints))] EntryPoint entryPoint)
        {
            await using var harness = new EventHarness(entryPoint);
            await harness.InitializeAsync().ConfigureAwait(false);
            ConcurrentQueue<string> forged = harness.AddForgedSessionReceiver(3);

            await harness.DeliverAsync("forged").ConfigureAwait(false);

            Assert.That(forged, Is.Empty, "A session no SessionManager created must get no grants.");
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(s_forged));
        }

        /// <summary>
        /// An audit event is dropped on every entry point while auditing is off, and over a
        /// channel that is not confidential. The EventManager helper used to deliver it.
        /// </summary>
        [Test]
        public async Task AuditEventNeedsAuditingAndConfidentialChannelOnEveryEntryPointAsync(
            [ValueSource(nameof(s_eventEntryPoints))] EntryPoint entryPoint,
            [Values] bool auditing,
            [Values] bool confidential)
        {
            await using var harness = new EventHarness(entryPoint);
            harness.Auditing = auditing;
            if (confidential)
            {
                harness.UseConfidentialTransport();
            }
            await harness.InitializeAsync().ConfigureAwait(false);

            await harness.DeliverAsync("audit", audit: true).ConfigureAwait(false);

            string[] expected = auditing && confidential ? s_audit : [];
            Assert.That(harness.AliceEvents.ToArray(), Is.EqualTo(expected));
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(expected));
        }

        /// <summary>
        /// An audit event over a confidential channel with auditing on still needs
        /// ReceiveEvents on its EventType (SecurityAdmin-only for the audit types, #4675), on
        /// every entry point.
        /// </summary>
        [Test]
        public async Task AuditEventStillChecksEventTypePermissionsOnEveryEntryPointAsync(
            [ValueSource(nameof(s_eventEntryPoints))] EntryPoint entryPoint)
        {
            await using var harness = new EventHarness(entryPoint);
            harness.Auditing = true;
            harness.UseConfidentialTransport();
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.SetAliceRole(false);
            await harness.PublishAsync().ConfigureAwait(false);

            await harness.DeliverAsync("audit", audit: true).ConfigureAwait(false);

            Assert.That(harness.AliceEvents, Is.Empty);
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(s_audit));
        }

        /// <summary>
        /// The notifier's access restrictions apply on every entry point that knows the
        /// notifier: an EncryptionRequired notifier delivers nothing over an unencrypted
        /// channel. The EventManager helper and condition refresh used to ignore them.
        /// </summary>
        [Test]
        public async Task NotifierAccessRestrictionsApplyOnEveryEntryPointAsync(
            [ValueSource(nameof(s_notifierEntryPoints))] EntryPoint entryPoint)
        {
            await using var harness = new EventHarness(entryPoint);
            harness.Notifier.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
            await harness.InitializeAsync().ConfigureAwait(false);

            await harness.DeliverAsync("restricted").ConfigureAwait(false);

            Assert.That(harness.AliceEvents, Is.Empty);
            Assert.That(harness.BobEvents, Is.Empty);
        }

        /// <summary>
        /// Repeated delivery through the EventManager helper reuses the notifier's cached
        /// verdicts instead of validating each event again, as the notifier channel does.
        /// </summary>
        [Test]
        public async Task EventManagerHelperSharesTheNotifierPermissionCacheAsync()
        {
            await using var harness = new EventHarness(EntryPoint.EventManager);
            await harness.InitializeAsync().ConfigureAwait(false);

            await harness.DeliverAsync("first").ConfigureAwait(false);
            await harness.DeliverAsync("second").ConfigureAwait(false);
            harness.SetEntryPoint(EntryPoint.Notifier);
            await harness.DeliverAsync("third").ConfigureAwait(false);

            Assert.That(harness.AliceEvents.ToArray(), Is.EqualTo(s_cached));
            harness.AssertPermissionValidationCount(1);
        }

        /// <summary>
        /// A disposed notifier delivers nothing, on the list and the single-item path.
        /// </summary>
        [Test]
        public async Task DisposedNotifierDeliversNothingAsync(
            [Values(EntryPoint.EventManager, EntryPoint.ConditionRefresh)] EntryPoint entryPoint)
        {
            await using var harness = new EventHarness(entryPoint);
            await harness.InitializeAsync().ConfigureAwait(false);
            await harness.DisposeNotifierAsync().ConfigureAwait(false);

            await harness.DeliverAsync("disposed").ConfigureAwait(false);

            Assert.That(harness.AliceEvents, Is.Empty);
            Assert.That(harness.BobEvents, Is.Empty);
        }

        /// <summary>
        /// An item that monitors no notifier and has no node manager to check its permissions
        /// gets no event (fail closed), and an empty or all-null list is a no-op.
        /// </summary>
        [Test]
        public async Task UnboundItemWithoutNodeManagerGetsNoEventAsync()
        {
            await using var harness = new EventHarness(EntryPoint.EventManagerUnbound);
            await harness.InitializeAsync().ConfigureAwait(false);

            await harness.DeliverWithoutNodeManagerAsync("no-owner").ConfigureAwait(false);

            Assert.That(harness.AliceEvents, Is.Empty);
            Assert.That(harness.BobEvents, Is.Empty);
        }

        /// <summary>
        /// A cancelled delivery throws on every entry point that runs on the caller.
        /// </summary>
        [Test]
        public async Task CancelledDeliveryThrowsAsync(
            [Values(EntryPoint.EventManager, EntryPoint.EventManagerUnbound, EntryPoint.EventManagerMixed)]
            EntryPoint entryPoint)
        {
            await using var harness = new EventHarness(entryPoint);
            await harness.InitializeAsync().ConfigureAwait(false);

            Assert.That(
                async () => await harness.DeliverCancelledAsync("cancelled").ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(harness.AliceEvents, Is.Empty);
        }

        /// <summary>
        /// Items linked to the notifier through the node manager's event registration (which
        /// sets no handle link) are delivered through that registration on the EventManager
        /// helper and condition refresh, so the notifier's restrictions apply to them.
        /// </summary>
        [Test]
        public async Task RegisteredItemsUseTheNotifierRegistrationAsync(
            [Values(EntryPoint.EventManagerUnbound, EntryPoint.ConditionRefresh)] EntryPoint entryPoint,
            [Values] bool restricted)
        {
            await using var harness = new EventHarness(entryPoint);
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.UseNodeManagerRegistrations();
            if (restricted)
            {
                harness.RestrictRegisteredNotifiers();
            }

            await harness.DeliverAsync("registered").ConfigureAwait(false);

            Assert.That(harness.AliceEvents.ToArray(), Is.EqualTo(restricted ? Array.Empty<string>() : s_registered));
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(restricted ? Array.Empty<string>() : s_registered));
        }

        /// <summary>
        /// Condition refresh queues events only for the session authorization of the refresh
        /// request: after the user's authorization changed, a refresh admitted for the earlier
        /// one delivers nothing to that subscriber, and a refresh for the current one does.
        /// </summary>
        [Test]
        public async Task RefreshAdmittedForAnEarlierAuthorizationDeliversNothingAsync()
        {
            await using var harness = new EventHarness(EntryPoint.ConditionRefresh);
            await harness.InitializeAsync().ConfigureAwait(false);
            List<OperationContext> earlier = harness.CaptureRefreshContexts();
            try
            {
                harness.SetAliceRole(false);
                await harness.PublishAsync().ConfigureAwait(false);
                harness.SetAliceRole(true);
                await harness.PublishAsync().ConfigureAwait(false);

                await harness.RefreshAsync("stale", earlier).ConfigureAwait(false);
                Assert.That(harness.AliceEvents, Is.Empty);

                await harness.DeliverAsync("current").ConfigureAwait(false);
                Assert.That(harness.AliceEvents.ToArray(), Is.EqualTo(s_current));
            }
            finally
            {
                foreach (OperationContext context in earlier)
                {
                    context.Dispose();
                }
            }
        }

        /// <summary>
        /// An item that monitors all events and is registered only on the root notifiers of
        /// the source manager is checked against that root registration by the EventManager
        /// helper, not delivered as unbound.
        /// </summary>
        [Test]
        public async Task AllEventsItemUsesTheSourceManagerRootRegistrationAsync([Values] bool restricted)
        {
            await using var harness = new EventHarness(EntryPoint.EventManagerUnbound);
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.UseNodeManagerRegistrations(onServer: false);
            if (restricted)
            {
                harness.RestrictRegisteredNotifiers();
            }

            await harness.DeliverAsync("registered").ConfigureAwait(false);

            Assert.That(harness.AliceEvents.ToArray(), Is.EqualTo(restricted ? Array.Empty<string>() : s_registered));
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(restricted ? Array.Empty<string>() : s_registered));
        }

        /// <summary>
        /// An item registered on its notifier in another node manager than the one that
        /// reports the event is checked against the registration in its own manager.
        /// </summary>
        [Test]
        public async Task ItemRegisteredInItsOwnManagerUsesThatRegistrationAsync([Values] bool restricted)
        {
            await using var harness = new EventHarness(EntryPoint.EventManagerUnbound);
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.UseOtherManagerRegistrations();
            if (restricted)
            {
                harness.Notifier.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
            }

            await harness.DeliverAsync("registered").ConfigureAwait(false);

            Assert.That(harness.AliceEvents.ToArray(), Is.EqualTo(restricted ? Array.Empty<string>() : s_registered));
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(restricted ? Array.Empty<string>() : s_registered));
        }

        /// <summary>
        /// A role revoked while the role check of a delivery is still running stops that
        /// delivery: the approval of the earlier authorization is not queued, also for
        /// receivers that are not native event items.
        /// </summary>
        [Test]
        public async Task RevocationDuringTheRoleCheckDropsTheEventAsync([Values] bool bound)
        {
            await using var harness = new EventHarness(EntryPoint.EventManager);
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.RevokeAliceDuringHerRoleCheck();

            await harness.DeliverThroughCheckingManagerAsync("revoked", bound).ConfigureAwait(false);

            Assert.That(harness.AliceEvents, Is.Empty);
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(s_revoked));
        }

        /// <summary>
        /// Of several root registrations of an all-events item, the one with every effective
        /// restriction is used: a root without its own AccessRestrictions has its namespace's
        /// DefaultAccessRestrictions, so a root that explicitly has none does not let an event
        /// of the encryption-protected namespace through an unencrypted channel.
        /// </summary>
        [Test]
        public async Task MixedRootRegistrationsApplyTheNamespaceDefaultAsync(
            [Values] bool encryptedDefault,
            [Values] bool channelCallback)
        {
            await using var harness = new EventHarness(EntryPoint.EventManagerUnbound);
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.UseMixedRootRegistrations(encryptedDefault, channelCallback);

            await harness.DeliverAsync("registered").ConfigureAwait(false);

            Assert.That(harness.AliceEvents.ToArray(), Is.EqualTo(encryptedDefault ? Array.Empty<string>() : s_registered));
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(encryptedDefault ? Array.Empty<string>() : s_registered));
        }

        /// <summary>
        /// An item that moves to a session without the role while the role check of a
        /// delivery runs gets nothing: the approval for the earlier session, whose roles did
        /// not change, is not queued for the session the item moved to.
        /// </summary>
        [Test]
        public async Task SessionSwitchDuringTheRoleCheckDropsTheEventAsync([Values] bool bound)
        {
            await using var harness = new EventHarness(EntryPoint.EventManager);
            await harness.InitializeAsync().ConfigureAwait(false);
            await harness.MoveAliceToUnauthorizedSessionDuringHerRoleCheckAsync().ConfigureAwait(false);

            await harness.DeliverThroughCheckingManagerAsync("moved", bound).ConfigureAwait(false);

            Assert.That(harness.AliceEvents, Is.Empty);
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(s_moved));
        }

        /// <summary>
        /// A registration chosen among several roots queues the event only while the roots'
        /// restrictions are those it was chosen by: when the other root becomes stricter
        /// before the event is queued (such as during the awaited role check), the event is
        /// not queued through the chosen one.
        /// </summary>
        [Test]
        public async Task RootRestrictionChangeAfterTheChoiceDropsTheEventAsync(
            [Values] bool changed,
            [Values] bool viaCallbackDefault)
        {
            await using var harness = new EventHarness(EntryPoint.EventManagerUnbound);
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.UseMixedRootRegistrations(encryptedDefault: false, dynamicDefault: viaCallbackDefault);

            await harness.DeliverAfterOtherRootChangeAsync("registered", changed, viaCallbackDefault)
                .ConfigureAwait(false);

            Assert.That(harness.AliceEvents.ToArray(), Is.EqualTo(changed ? Array.Empty<string>() : s_registered));
        }

        /// <summary>
        /// A role change of another session while a subscriber's role check runs marks every
        /// identity stale, the subscriber's too, so its verdict is no longer current when the
        /// event is queued. The subscriber, whose own grants did not change, is checked again
        /// for its refreshed identity and still gets the event.
        /// </summary>
        [Test]
        public async Task RoleChangeOfAnotherSessionDuringTheRoleCheckStillDeliversAsync([Values] bool bound)
        {
            await using var harness = new EventHarness(EntryPoint.EventManager);
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.RevokeAliceDuringBobsRoleCheck();

            await harness.DeliverThroughCheckingManagerAsync("other-change", bound).ConfigureAwait(false);

            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(s_otherChange));
        }

        /// <summary>
        /// Every transport profile that gives the channel confidentiality lets audit events
        /// through the notifier, not only HTTPS Binary.
        /// </summary>
        [Test]
        public async Task AuditEventOverEachConfidentialTransportReachesTheNotifierAsync(
            [Values(
                Profiles.HttpsBinaryTransport,
                Profiles.HttpsJsonTransport,
                Profiles.HttpsOpenApiTransport,
                Profiles.UaWssTransport,
                Profiles.UaWssJsonTransport,
                Profiles.WssOpenApiTransport)] string transportProfileUri,
            [Values(EntryPoint.Notifier, EntryPoint.EventManager)] EntryPoint entryPoint)
        {
            await using var harness = new EventHarness(entryPoint);
            harness.Auditing = true;
            harness.UseConfidentialTransport(transportProfileUri);
            await harness.InitializeAsync().ConfigureAwait(false);

            await harness.DeliverAsync("audit", audit: true).ConfigureAwait(false);

            Assert.That(harness.AliceEvents.ToArray(), Is.EqualTo(s_audit));
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(s_audit));
        }

        /// <summary>
        /// A receiver whose notifier cannot be resolved (its handle getter throws) gets no
        /// event, and the other receivers still get theirs.
        /// </summary>
        [Test]
        public async Task ResolutionFailureOfOneReceiverDoesNotStopTheOthersAsync(
            [Values(EntryPoint.EventManager, EntryPoint.EventManagerUnbound)] EntryPoint entryPoint)
        {
            await using var harness = new EventHarness(entryPoint);
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.BreakAliceHandle();

            await harness.DeliverAsync("isolated").ConfigureAwait(false);

            Assert.That(harness.AliceEvents, Is.Empty);
            Assert.That(harness.BobEvents.ToArray(), Is.EqualTo(s_isolated));
        }

        /// <summary>
        /// A cancelled delivery throws even when every receiver is denied by its root
        /// registrations.
        /// </summary>
        [Test]
        public async Task CancelledDeliveryToDeniedReceiversThrowsAsync()
        {
            await using var harness = new EventHarness(EntryPoint.EventManagerUnbound);
            await harness.InitializeAsync().ConfigureAwait(false);
            harness.UseIncomparableRootRegistrations();

            Assert.That(
                async () => await harness.DeliverCancelledAsync("cancelled").ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(harness.AliceEvents, Is.Empty);
        }

        private static readonly string[] s_isolated = ["isolated"];
        private static readonly string[] s_otherChange = ["other-change"];
        private static readonly string[] s_moved = ["moved"];
        private static readonly string[] s_revoked = ["revoked"];
        private static readonly string[] s_registered = ["registered"];
        private static readonly string[] s_current = ["current"];
        private static readonly string[] s_granted = ["granted"];
        private static readonly string[] s_afterRevocation = ["after-revocation"];
        private static readonly string[] s_forged = ["forged"];
        private static readonly string[] s_audit = ["audit"];
        private static readonly string[] s_cached = ["first", "second", "third"];

        /// <summary>
        /// Exposes the root notifiers condition refresh walks.
        /// </summary>
        private sealed class RefreshNodeManager : TestableAsyncCustomNodeManager
        {
            public RefreshNodeManager(
                IServerInternal server,
                ApplicationConfiguration configuration,
                ILogger logger,
                params string[] namespaceUris)
                : base(server, configuration, false, logger, namespaceUris)
            {
            }

            public void AddRefreshRoot(NodeState notifier)
            {
                RootNotifiers[notifier.NodeId] = notifier;
            }

            /// <summary>
            /// Links an event item to a notifier the way a subscription to a root notifier
            /// does, without a handle link.
            /// </summary>
            public void RegisterEventItem(NodeState notifier, IEventMonitoredItem monitoredItem)
            {
                (_, ServiceResult result) = m_monitoredItemManager.SubscribeToEvents(
                    SystemContext, notifier, monitoredItem, false);
                Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            }
        }

        /// <summary>
        /// Real sessions, roles and permission checks over a Server-object notifier, with two
        /// subscribers that are granted ReceiveEvents through independent roles.
        /// </summary>
        private sealed class EventHarness : IAsyncDisposable
        {
            public EventHarness(EntryPoint entryPoint)
            {
                m_entryPoint = entryPoint;
                ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                m_server = DeterministicServerMock.Create(out m_queues);
                m_server.SetupGet(value => value.Telemetry).Returns(telemetry);
                m_server.SetupGet(value => value.MessageContext).Returns(ServiceMessageContext.CreateEmpty(telemetry));
                m_server.SetupGet(value => value.Auditing).Returns(() => Auditing);
                m_server.SetupGet(value => value.IdentityRegistry).Returns(new ServerIdentityRegistry(
                    new UserNamePasswordAuthenticator((handler, _) =>
                        new ValueTask<IUserIdentity>(new UserIdentity(handler)))));
                m_roles = new RoleManager();
                m_server.SetupGet(value => value.RoleManager).Returns(m_roles);
                SetAliceRole(true);
                Assert.That(m_roles.AddIdentity(ObjectIds.WellKnownRole_Operator, new IdentityMappingRuleType
                {
                    CriteriaType = IdentityCriteriaType.UserName,
                    Criteria = "bob"
                }).StatusCode, Is.EqualTo(StatusCodes.Good));
                var configuration = new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration
                    {
                        MinSessionTimeout = 1_000,
                        MaxSessionTimeout = 60_000,
                        MaxSessionCount = 10
                    }
                };
                var diagnostics = new Mock<IServerDiagnostics>();
                int nextSession = 0;
                diagnostics.Setup(value => value.CreateSessionDiagnosticsAsync(
                        It.IsAny<ServerSystemContext>(),
                        It.IsAny<SessionDiagnosticsDataType>(),
                        It.IsAny<DiagnosticsUpdateHandler>(),
                        It.IsAny<SessionSecurityDiagnosticsDataType>(),
                        It.IsAny<DiagnosticsUpdateHandler>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<NodeId>(new NodeId((uint)Interlocked.Increment(ref nextSession), 1)));
                m_server.SetupGet(value => value.Diagnostics).Returns(diagnostics.Object);
                m_sessions = new SessionManager(m_server.Object, configuration);
                m_server.SetupGet(value => value.SessionManager).Returns(m_sessions);
                m_configuration = configuration;
                m_nodes = new RefreshNodeManager(
                    m_server.Object, configuration, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
                Mock.Get(m_server.Object.NodeManager)
                    .Setup(value => value.GetManagerHandleAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns<NodeId, CancellationToken>((id, _) =>
                    {
                        NodeState? node = m_nodes.Find(id);
                        return new ValueTask<(NodeHandle? Handle, IAsyncNodeManager? Manager)>(
                            node == null ? (null, null) : (new NodeHandle(id, node), m_nodes));
                    });
                Mock.Get(m_server.Object.NodeManager)
                    .Setup(value => value.FindNodeInAddressSpaceAsync(
                        It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns<NodeId, CancellationToken>((id, _) => new ValueTask<NodeState?>(m_nodes.Find(id)));
                ArrayOf<RolePermissionType> permissions =
                [
                    new RolePermissionType
                    {
                        RoleId = ObjectIds.WellKnownRole_Observer,
                        Permissions = (uint)PermissionType.ReceiveEvents
                    },
                    new RolePermissionType
                    {
                        RoleId = ObjectIds.WellKnownRole_Operator,
                        Permissions = (uint)PermissionType.ReceiveEvents
                    }
                ];
                m_eventType = new BaseObjectTypeState
                {
                    NodeId = new NodeId("RestrictedEventType", m_nodes.NamespaceIndex),
                    BrowseName = new QualifiedName("RestrictedEventType", m_nodes.NamespaceIndex),
                    RolePermissions = permissions
                };
                m_source = new BaseObjectState(null)
                {
                    NodeId = new NodeId("RestrictedSource", m_nodes.NamespaceIndex),
                    BrowseName = new QualifiedName("RestrictedSource", m_nodes.NamespaceIndex),
                    RolePermissions = permissions,
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                Notifier = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                m_deliveryManager = new Mock<IAsyncNodeManager>();
                m_deliveryManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(async (IEventMonitoredItem item, IFilterTarget target, CancellationToken ct) =>
                    {
                        ServiceResult result = await m_nodes.ValidateEventRolePermissionsAsync(item, target, ct)
                            .ConfigureAwait(false);
                        if (item.Id == 1 && Interlocked.Exchange(ref m_afterAliceRoleCheck, null) is { } hook)
                        {
                            await hook().ConfigureAwait(false);
                        }
                        if (item.Id == 2 && Interlocked.Exchange(ref m_afterBobRoleCheck, null) is { } bobHook)
                        {
                            await bobHook().ConfigureAwait(false);
                        }
                        return result;
                    });
                m_monitored = new MonitoredNode2(m_deliveryManager.Object, m_server.Object, Notifier);
                m_certificate = CertificateBuilder.Create("CN=Event Delivery Parity").SetRSAKeySize(2048).CreateForRSA();
                var endpoint = new EndpointDescription
                {
                    EndpointUrl = "opc.tcp://localhost/event-parity",
                    SecurityMode = MessageSecurityMode.None,
                    SecurityPolicyUri = SecurityPolicies.None,
                    UserIdentityTokens =
                    [
                        new UserTokenPolicy
                        {
                            PolicyId = "username",
                            TokenType = UserTokenType.UserName,
                            SecurityPolicyUri = SecurityPolicies.None
                        }
                    ]
                };
                m_channel = new SecureChannelContext("event-parity", endpoint, RequestEncoding.Binary);
            }

            /// <summary>Gets or sets whether the server audits.</summary>
            public bool Auditing { get; set; }

            /// <summary>Gets the notifier the bound items monitor.</summary>
            public BaseObjectState Notifier { get; }

            /// <summary>Gets the events delivered to the subscriber whose role can be revoked.</summary>
            public ConcurrentQueue<string> AliceEvents { get; } = new();

            /// <summary>Gets the events delivered to the independently granted subscriber.</summary>
            public ConcurrentQueue<string> BobEvents { get; } = new();

            /// <summary>
            /// Registers the nodes, creates and activates the two sessions and their receivers.
            /// </summary>
            public async ValueTask InitializeAsync()
            {
                await m_nodes.AddPredefinedNodePublicAsync(m_nodes.SystemContext, m_eventType).ConfigureAwait(false);
                await m_nodes.AddNodeAsync(m_nodes.SystemContext, NodeId.Null, m_source).ConfigureAwait(false);
                m_condition = new ConditionState(null);
                m_condition.Create(
                    m_nodes.SystemContext,
                    new NodeId("RetainedCondition", m_nodes.NamespaceIndex),
                    new QualifiedName("RetainedCondition", m_nodes.NamespaceIndex),
                    new LocalizedText("RetainedCondition"),
                    true);
                m_condition.Retain!.Value = true;
                m_condition.EventType!.Value = m_eventType.NodeId;
                m_condition.SourceNode!.Value = m_source.NodeId;
                m_nodes.AddRefreshRoot(m_condition);
                m_alice = await CreateSessionAsync("alice").ConfigureAwait(false);
                m_bob = await CreateSessionAsync("bob").ConfigureAwait(false);
                AddReceiver(CreateReceiver(1, m_alice.Session, AliceEvents));
                AddReceiver(CreateReceiver(2, m_bob.Session, BobEvents));
                await PublishAsync().ConfigureAwait(false);
            }

            /// <summary>
            /// Gives the modeled channel TLS confidentiality through
            /// <paramref name="transportProfileUri"/>, by default HTTPS Binary.
            /// </summary>
            public void UseConfidentialTransport(string transportProfileUri = Profiles.HttpsBinaryTransport)
            {
                string scheme = transportProfileUri is Profiles.UaWssTransport or Profiles.UaWssJsonTransport or
                    Profiles.WssOpenApiTransport ? "wss" : "https";
                m_channel.EndpointDescription!.EndpointUrl = scheme + "://localhost/event-parity";
                m_channel.EndpointDescription.TransportProfileUri = transportProfileUri;
            }

            /// <summary>
            /// Makes the handle getter of Alice's receivers throw, as a disposed custom
            /// receiver may.
            /// </summary>
            public void BreakAliceHandle()
            {
                m_receivers[0].Bound.SetupGet(value => value.ManagerHandle)
                    .Throws(new ObjectDisposedException("alice-receiver"));
                m_receivers[0].Unbound.SetupGet(value => value.ManagerHandle)
                    .Throws(new ObjectDisposedException("alice-receiver"));
            }

            /// <summary>
            /// Registers the unbound receivers on two roots with incomparable explicit
            /// restrictions (SigningRequired and EncryptionRequired), so no registration
            /// covers both and every receiver is denied.
            /// </summary>
            public void UseIncomparableRootRegistrations()
            {
                UseMixedRootRegistrations(encryptedDefault: false);
                m_open!.AccessRestrictions = AccessRestrictionType.SigningRequired;
                m_condition!.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
            }

            /// <summary>
            /// Switches the entry point the next deliveries use.
            /// </summary>
            public void SetEntryPoint(EntryPoint entryPoint)
            {
                m_entryPoint = entryPoint;
            }

            /// <summary>
            /// Grants or revokes the Observer role of the first subscriber.
            /// </summary>
            public void SetAliceRole(bool grant)
            {
                var rule = new IdentityMappingRuleType
                {
                    CriteriaType = IdentityCriteriaType.UserName,
                    Criteria = "alice"
                };
                ServiceResult result = grant
                    ? m_roles.AddIdentity(ObjectIds.WellKnownRole_Observer, rule)
                    : m_roles.RemoveIdentity(ObjectIds.WellKnownRole_Observer, rule);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            }

            /// <summary>
            /// Runs Publish request admission so the live roles of both sessions are reconciled.
            /// </summary>
            public async ValueTask PublishAsync()
            {
                foreach (CreateSessionResult created in new[] { m_alice, m_bob })
                {
                    using OperationContext context = await m_sessions.ValidateRequestAsync(
                        new RequestHeader
                        {
                            AuthenticationToken = created.AuthenticationToken,
                            Timestamp = DateTimeUtc.Now
                        }, m_channel, RequestType.Publish, RequestLifetime.None).ConfigureAwait(false);
                }
            }

            /// <summary>
            /// Adds a receiver whose session was not created by the SessionManager but whose
            /// identity claims the Observer role.
            /// </summary>
            public ConcurrentQueue<string> AddForgedSessionReceiver(uint id)
            {
                var events = new ConcurrentQueue<string>();
                var identity = new Mock<IUserIdentity>();
                identity.SetupGet(value => value.GrantedRoleIds).Returns([ObjectIds.WellKnownRole_Observer]);
                var session = new Mock<ISession>();
                session.SetupGet(value => value.Id).Returns(new NodeId(id + 100));
                session.SetupGet(value => value.EffectiveIdentity).Returns(identity.Object);
                session.SetupGet(value => value.PreferredLocales).Returns([]);
                session.SetupGet(value => value.EndpointDescription).Returns(m_channel.EndpointDescription!);
                AddReceiver(CreateReceiver(id, session.Object, events));
                return events;
            }

            /// <summary>
            /// Delivers one event through the current entry point and waits until it is delivered.
            /// </summary>
            public async ValueTask DeliverAsync(string message, bool audit = false)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                switch (m_entryPoint)
                {
                    case EntryPoint.Notifier:
                        await m_monitored.OnReportEventAsync(
                            m_server.Object.DefaultSystemContext, Notifier, CreateEvent(message, audit),
                            timeout.Token).ConfigureAwait(false);
                        await m_monitored.WaitForPendingNotificationsAsync(timeout.Token).ConfigureAwait(false);
                        break;
                    case EntryPoint.EventManager:
                        await EventManager.ReportEventAsync(
                            CreateEvent(message, audit), m_nodes, Receivers(bound: true), timeout.Token)
                            .ConfigureAwait(false);
                        break;
                    case EntryPoint.EventManagerUnbound:
                        await EventManager.ReportEventAsync(
                            CreateEvent(message, audit), m_nodes, Receivers(bound: false), timeout.Token)
                            .ConfigureAwait(false);
                        break;
                    case EntryPoint.EventManagerMixed:
                        await EventManager.ReportEventAsync(
                            CreateEvent(message, audit), m_nodes, MixedReceivers(), timeout.Token)
                            .ConfigureAwait(false);
                        break;
                    case EntryPoint.ConditionRefresh:
                        Assert.That(audit, Is.False, "Condition refresh reports conditions.");
                        List<OperationContext> contexts = CaptureRefreshContexts();
                        try
                        {
                            await RefreshAsync(message, contexts).ConfigureAwait(false);
                        }
                        finally
                        {
                            foreach (OperationContext context in contexts)
                            {
                                context.Dispose();
                            }
                        }
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(m_entryPoint));
                }
            }

            /// <summary>
            /// Links the unbound receivers to the notifier through the node manager's event
            /// registration, and uses them instead of the bound ones for condition refresh.
            /// </summary>
            public void UseNodeManagerRegistrations(bool onServer = true)
            {
                // a Server subscription is linked to the Server object and to each root notifier.
                Notifier.EventNotifier = EventNotifiers.SubscribeToEvents;
                m_condition!.EventNotifier = EventNotifiers.SubscribeToEvents;
                foreach ((_, Mock<IEventMonitoredItem> unbound) in m_receivers)
                {
                    if (onServer)
                    {
                        m_nodes.RegisterEventItem(Notifier, unbound.Object);
                    }
                    m_nodes.RegisterEventItem(m_condition, unbound.Object);
                }
                m_useBound = false;
            }

            /// <summary>
            /// Links the unbound receivers to the notifier in a second node manager that owns
            /// them, so the reporting node manager holds no registration of them.
            /// </summary>
            public void UseOtherManagerRegistrations()
            {
                m_other = new RefreshNodeManager(
                    m_server.Object, m_configuration, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
                Notifier.EventNotifier = EventNotifiers.SubscribeToEvents;
                foreach ((_, Mock<IEventMonitoredItem> unbound) in m_receivers)
                {
                    m_other.RegisterEventItem(Notifier, unbound.Object);
                    unbound.SetupGet(value => value.NodeManager).Returns(m_other);
                }
                m_useBound = false;
            }

            /// <summary>
            /// Revokes Alice's role, and reconciles it, once her next role check has passed.
            /// </summary>
            public void RevokeAliceDuringHerRoleCheck()
            {
                m_afterAliceRoleCheck = async () =>
                {
                    SetAliceRole(false);
                    await PublishAsync().ConfigureAwait(false);
                };
            }

            /// <summary>
            /// Moves Alice's receivers to the session of a user without a role once her next
            /// role check has passed, leaving her roles as they are.
            /// </summary>
            public async ValueTask MoveAliceToUnauthorizedSessionDuringHerRoleCheckAsync()
            {
                Session carol = (await CreateSessionAsync("carol").ConfigureAwait(false)).Session;
                m_afterAliceRoleCheck = () =>
                {
                    m_receivers[0].Bound.SetupGet(value => value.Session).Returns(carol);
                    m_receivers[0].Unbound.SetupGet(value => value.Session).Returns(carol);
                    m_receivers[0].Bound.SetupGet(value => value.EffectiveIdentity).Returns(() => carol.EffectiveIdentity);
                    m_receivers[0].Unbound.SetupGet(value => value.EffectiveIdentity).Returns(() => carol.EffectiveIdentity);
                    return Task.CompletedTask;
                };
            }

            /// <summary>
            /// Registers the unbound receivers on two root notifiers: the condition, which has
            /// no AccessRestrictions of its own and so the namespace default, and a root that
            /// explicitly has none. The namespace default requires encryption when
            /// <paramref name="encryptedDefault"/> is set; with <paramref name="channelCallback"/>
            /// a read callback reports it only to a reader with the subscriber's channel.
            /// </summary>
            public void UseMixedRootRegistrations(
                bool encryptedDefault,
                bool channelCallback = false,
                bool dynamicDefault = false)
            {
                var metadata = new NamespaceMetadataState(null);
                metadata.AddDefaultAccessRestrictions(m_nodes.SystemContext);
                ushort restrictions = (ushort)(encryptedDefault
                    ? AccessRestrictionType.EncryptionRequired
                    : AccessRestrictionType.None);
                metadata.DefaultAccessRestrictions!.Value = restrictions;
                if (channelCallback)
                {
                    metadata.DefaultAccessRestrictions.ValueSource = VariableValueSource.Callback(
                        (NodeCallbackContext callbackContext, BaseVariableState _, ref Variant value) =>
                    {
                        bool channel = (callbackContext.SystemContext as ServerSystemContext)?
                            .OperationContext?.ChannelContext != null;
                        value = new Variant(channel ? restrictions : (ushort)AccessRestrictionType.None);
                        return ServiceResult.Good;
                    });
                }
                else if (dynamicDefault)
                {
                    // a callback-backed default: its changes do not move the default generation.
                    m_dynamicDefault = restrictions;
                    metadata.DefaultAccessRestrictions.ValueSource = VariableValueSource.Callback(
                        (NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                    {
                        value = new Variant(Volatile.Read(ref m_dynamicDefault));
                        return ServiceResult.Good;
                    });
                }
                DeterministicServerMock.SetNamespaceMetadata(m_server, m_nodes.NamespaceIndex, metadata);
                var open = new BaseObjectState(null)
                {
                    NodeId = new NodeId("OpenRoot", m_nodes.NamespaceIndex),
                    BrowseName = new QualifiedName("OpenRoot", m_nodes.NamespaceIndex),
                    EventNotifier = EventNotifiers.SubscribeToEvents,
                    AccessRestrictions = AccessRestrictionType.None
                };
                m_nodes.AddRefreshRoot(open);
                m_open = open;
                m_condition!.EventNotifier = EventNotifiers.SubscribeToEvents;
                foreach ((_, Mock<IEventMonitoredItem> unbound) in m_receivers)
                {
                    m_nodes.RegisterEventItem(open, unbound.Object);
                    m_nodes.RegisterEventItem(m_condition, unbound.Object);
                }
                m_useBound = false;
            }

            /// <summary>
            /// Chooses Alice's root registration, requires encryption on the other root when
            /// <paramref name="change"/> is set, then delivers through the chosen one. With
            /// <paramref name="viaCallbackDefault"/> the inheriting root becomes stricter
            /// through its callback-backed namespace default instead.
            /// </summary>
            public async ValueTask DeliverAfterOtherRootChangeAsync(string message, bool change, bool viaCallbackDefault = false)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                IEventMonitoredItem alice = m_receivers[0].Unbound.Object;
                (MonitoredNode2? chosen, bool ambiguous, RootRestrictionSnapshot? roots) =
                    await m_nodes.FindRootEventNotifierAsync(alice, timeout.Token).ConfigureAwait(false);
                Assert.That(ambiguous, Is.False);
                Assert.That(chosen, Is.Not.Null);
                Assert.That(roots, Is.Not.Null);
                if (change && viaCallbackDefault)
                {
                    Volatile.Write(ref m_dynamicDefault, (ushort)AccessRestrictionType.EncryptionRequired);
                }
                else if (change)
                {
                    NodeState other = ReferenceEquals(chosen!.Node, m_open) ? m_condition! : m_open!;
                    other.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
                }
                await chosen!.DeliverEventAsync(
                    CreateEvent(message, false), alice, EventDeliveryAdmission.ForRoots(roots!), timeout.Token)
                    .ConfigureAwait(false);
            }

            /// <summary>
            /// Revokes Alice's role once Bob's next role check has passed, without the Publish
            /// that reconciles the sessions: every identity is then stale, Bob's included.
            /// </summary>
            public void RevokeAliceDuringBobsRoleCheck()
            {
                m_afterBobRoleCheck = () =>
                {
                    SetAliceRole(false);
                    return Task.CompletedTask;
                };
            }

            /// <summary>
            /// Delivers through the engine with the node manager whose role check can revoke
            /// during the check.
            /// </summary>
            public async ValueTask DeliverThroughCheckingManagerAsync(string message, bool bound)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await EventDeliveryEngine.DeliverAsync(
                    m_server.Object, m_deliveryManager.Object, CreateEvent(message, false), Receivers(bound),
                    timeout.Token).ConfigureAwait(false);
            }

            /// <summary>
            /// Requires encryption on every notifier the registered receivers are linked to.
            /// </summary>
            public void RestrictRegisteredNotifiers()
            {
                Notifier.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
                m_condition!.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
            }

            /// <summary>
            /// The request context of a condition refresh per subscriber session, as a
            /// subscription's ConditionRefresh creates it.
            /// </summary>
            public List<OperationContext> CaptureRefreshContexts()
            {
                var contexts = new List<OperationContext>();
                var seen = new HashSet<ISession>();
                foreach (IEventMonitoredItem item in Receivers(bound: m_useBound))
                {
                    if (seen.Add(item.Session!))
                    {
                        contexts.Add(new OperationContext(item.Session!, DiagnosticsMasks.None));
                    }
                }
                return contexts;
            }

            /// <summary>
            /// Refreshes the retained condition for the items of each request context.
            /// </summary>
            public async ValueTask RefreshAsync(string message, List<OperationContext> contexts)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                m_condition!.Message!.Value = new LocalizedText(message);
                foreach (OperationContext context in contexts)
                {
                    var items = Receivers(bound: m_useBound)
                        .Where(item => ReferenceEquals(item.Session, context.Session))
                        .ToList();
                    ServiceResult result = await m_nodes.ConditionRefreshAsync(
                        context, items, timeout.Token).ConfigureAwait(false);
                    Assert.That(ServiceResult.IsGood(result), Is.True);
                }
            }

            /// <summary>
            /// Disposes the notifier's MonitoredNode2 before a delivery.
            /// </summary>
            public async ValueTask DisposeNotifierAsync()
            {
                await m_monitored.DisposeAsync().ConfigureAwait(false);
            }

            /// <summary>
            /// Delivers to the unbound receivers without a node manager, then to an empty and an
            /// all-null list.
            /// </summary>
            public async ValueTask DeliverWithoutNodeManagerAsync(string message)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await EventDeliveryEngine.DeliverAsync(
                    m_server.Object, null, CreateEvent(message, false), Receivers(bound: false), timeout.Token)
                    .ConfigureAwait(false);
                await EventDeliveryEngine.DeliverAsync(
                    m_server.Object, m_nodes, CreateEvent(message, false), [], timeout.Token)
                    .ConfigureAwait(false);
                await EventDeliveryEngine.DeliverAsync(
                    m_server.Object, m_nodes, CreateEvent(message, false), [null!, null!], timeout.Token)
                    .ConfigureAwait(false);
            }

            /// <summary>
            /// Delivers through the current entry point with a cancelled token.
            /// </summary>
            public async ValueTask DeliverCancelledAsync(string message)
            {
                using var cancelled = new CancellationTokenSource();
                await cancelled.CancelAsync().ConfigureAwait(false);
                await EventManager.ReportEventAsync(
                    CreateEvent(message, false), m_nodes, CurrentReceivers(), cancelled.Token)
                    .ConfigureAwait(false);
            }

            /// <summary>
            /// Asserts how often the notifier validated the role permissions of each subscriber.            /// </summary>
            public void AssertPermissionValidationCount(int count)
            {
                foreach (uint id in new uint[] { 1, 2 })
                {
                    m_deliveryManager.Verify(value => value.ValidateEventRolePermissionsAsync(
                        It.Is<IEventMonitoredItem>(item => item.Id == id),
                        It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()), Times.Exactly(count));
                }
            }

            public async ValueTask DisposeAsync()
            {
                await m_monitored.DisposeAsync().ConfigureAwait(false);
                foreach (ISession session in m_sessions.GetSessions())
                {
                    await m_sessions.CloseSessionAsync(session.Id).ConfigureAwait(false);
                }
                await m_nodes.DisposeAsync().ConfigureAwait(false);
                if (m_other != null)
                {
                    await m_other.DisposeAsync().ConfigureAwait(false);
                }
                m_sessions.Dispose();
                m_roles.Dispose();
                m_certificate.Dispose();
                m_queues.Dispose();
            }

            /// <summary>
            /// Alternates bound and unbound receivers and adds a null entry.
            /// </summary>
            private List<IEventMonitoredItem> MixedReceivers()
            {
                var receivers = new List<IEventMonitoredItem> { null! };
                for (int ii = 0; ii < m_receivers.Count; ii++)
                {
                    receivers.Add(ii % 2 == 0 ? m_receivers[ii].Bound.Object : m_receivers[ii].Unbound.Object);
                }
                return receivers;
            }

            private List<IEventMonitoredItem> CurrentReceivers()
            {
                return m_entryPoint switch
                {
                    EntryPoint.EventManagerUnbound => Receivers(bound: false),
                    EntryPoint.EventManagerMixed => MixedReceivers(),
                    _ => Receivers(bound: true)
                };
            }

            private List<IEventMonitoredItem> Receivers(bool bound)
            {
                var receivers = new List<IEventMonitoredItem>();
                foreach ((Mock<IEventMonitoredItem> boundItem, Mock<IEventMonitoredItem> unboundItem) in m_receivers)
                {
                    receivers.Add(bound ? boundItem.Object : unboundItem.Object);
                }
                return receivers;
            }

            private void AddReceiver((Mock<IEventMonitoredItem> Bound, Mock<IEventMonitoredItem> Unbound) receiver)
            {
                m_receivers.Add(receiver);
                m_monitored.Add(receiver.Bound.Object);
            }

            private BaseEventState CreateEvent(string message, bool audit)
            {
                BaseEventState evt = audit ? new AuditEventState(null) : new BaseEventState(null);
                evt.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(evt)
                {
                    Value = m_eventType.NodeId
                };
                evt.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(evt)
                {
                    Value = m_source.NodeId
                };
                evt.Message = new PropertyState<LocalizedText>.Implementation<VariantBuilder>(evt)
                {
                    Value = new LocalizedText(message)
                };
                return evt;
            }

            /// <summary>
            /// Creates the bound and the unbound receiver of one subscriber, recording the
            /// messages queued on either.
            /// </summary>
            private (Mock<IEventMonitoredItem> Bound, Mock<IEventMonitoredItem> Unbound) CreateReceiver(
                uint id, ISession session, ConcurrentQueue<string> events)
            {
                return (Create(true), Create(false));

                Mock<IEventMonitoredItem> Create(bool bound)
                {
                    var item = new Mock<IEventMonitoredItem>();
                    item.SetupGet(value => value.Id).Returns(id);
                    item.SetupGet(value => value.NodeId).Returns(Notifier.NodeId);
                    item.SetupGet(value => value.MonitoringAllEvents).Returns(Notifier.NodeId == ObjectIds.Server);
                    item.SetupGet(value => value.Session).Returns(session);
                    item.SetupGet(value => value.EffectiveIdentity).Returns(() => session.EffectiveIdentity);
                    if (bound)
                    {
                        item.SetupGet(value => value.ManagerHandle).Returns(
                            new NodeHandle(Notifier.NodeId, Notifier) { MonitoredNode = m_monitored });
                    }
                    item.Setup(value => value.QueueEvent(It.IsAny<IFilterTarget>()))
                        .Callback<IFilterTarget>(target => events.Enqueue(MessageOf(target)));
                    return item;
                }
            }

            private static string MessageOf(IFilterTarget target)
            {
                BaseEventState? evt = target as BaseEventState ?? (target as InstanceStateSnapshot)?.Handle as BaseEventState;
                return evt?.Message?.Value.Text ?? "<unknown>";
            }

            private async ValueTask<CreateSessionResult> CreateSessionAsync(string userName)
            {
                using var context = new OperationContext(
                    new RequestHeader(), m_channel, RequestType.CreateSession, RequestLifetime.None);
                CreateSessionResult created = await m_sessions.CreateSessionAsync(
                    context, m_certificate, userName, default, new ApplicationDescription(),
                    m_channel.EndpointDescription!.EndpointUrl, null, [], 60_000, 65_536).ConfigureAwait(false);
                using var activation = new OperationContext(
                    new RequestHeader(), m_channel, RequestType.ActivateSession, RequestLifetime.None);
                var token = new UserNameIdentityToken
                {
                    PolicyId = "username",
                    UserName = userName,
                    Password = new ByteString(new byte[] { 1 })
                };
                await m_sessions.ActivateSessionAsync(
                    activation, created.AuthenticationToken, new SignatureData(), new ExtensionObject(token),
                    new SignatureData(), []).ConfigureAwait(false);
                return created;
            }

            private readonly Mock<IServerInternal> m_server;
            private readonly MonitoredItemQueueFactory m_queues;
            private readonly RoleManager m_roles;
            private readonly SessionManager m_sessions;
            private readonly RefreshNodeManager m_nodes;
            private readonly BaseObjectTypeState m_eventType;
            private readonly BaseObjectState m_source;
            private readonly Mock<IAsyncNodeManager> m_deliveryManager;
            private readonly MonitoredNode2 m_monitored;
            private readonly Certificate m_certificate;
            private readonly SecureChannelContext m_channel;
            private readonly List<(Mock<IEventMonitoredItem> Bound, Mock<IEventMonitoredItem> Unbound)> m_receivers = [];
            private readonly ApplicationConfiguration m_configuration;
            private RefreshNodeManager? m_other;
            private Func<Task>? m_afterAliceRoleCheck;
            private Func<Task>? m_afterBobRoleCheck;
            private BaseObjectState? m_open;
            private ushort m_dynamicDefault;
            private EntryPoint m_entryPoint;
            private bool m_useBound = true;
            private ConditionState? m_condition;
            private CreateSessionResult m_alice = null!;
            private CreateSessionResult m_bob = null!;
        }
    }
}
