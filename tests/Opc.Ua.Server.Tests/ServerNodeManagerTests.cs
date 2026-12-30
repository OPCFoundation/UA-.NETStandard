// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Historian.InMemory;
using Opc.Ua.Tests;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    [TestFixture]
    [Category("ServerNodeManager")]
    [Parallelizable]
    public class ServerNodeManagerTests
    {
        private static readonly string[] s_declaredAndContributedProfiles =
            ["urn:profile:declared", "urn:profile:contributed"];

        private static readonly string[] s_declaredProfiles = ["urn:profile:declared"];

        private Mock<IServerInternal> m_serverMock = null!;
        private Mock<ISubscriptionManager> m_subscriptionManagerMock = null!;

        private void SetupServerMock(IHistorianProviderRegistry? historians = null)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();

            var namespaces = new NamespaceTable();
            namespaces.Append(Ua.Namespaces.OpcUa);
            var serverUris = new StringTable();
            var typeTree = new TypeTable(namespaces);
            var messageContext = new ServiceMessageContext(telemetry, EncodeableFactory.Create())
            {
                NamespaceUris = namespaces,
                ServerUris = serverUris
            };

            m_subscriptionManagerMock = new Mock<ISubscriptionManager>();

            var masterNodeManagerMock = new Mock<IMasterNodeManager>();
            masterNodeManagerMock.Setup(m => m.RemoveReferencesAsync(It.IsAny<List<LocalReference>>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask());

            m_serverMock = new Mock<IServerInternal>();
            if (historians != null)
            {
                m_serverMock.As<IHistorianRegistryProvider>().SetupGet(s => s.HistorianRegistry).Returns(historians);
            }
            m_serverMock.Setup(s => s.Telemetry).Returns(telemetry);
            m_serverMock.Setup(s => s.NamespaceUris).Returns(namespaces);
            m_serverMock.Setup(s => s.ServerUris).Returns(serverUris);
            m_serverMock.Setup(s => s.TypeTree).Returns(typeTree);
            m_serverMock.Setup(s => s.MessageContext).Returns(messageContext);
            m_serverMock.Setup(s => s.NodeManager).Returns(masterNodeManagerMock.Object);
            m_serverMock.Setup(s => s.NamespaceMetadata).Returns(Mock.Of<INamespaceMetadataService>());
            m_serverMock.Setup(s => s.SubscriptionManager).Returns(m_subscriptionManagerMock.Object);
            m_serverMock.Setup(s => s.Factory).Returns(new Mock<IEncodeableFactory>().Object);

            var defSysContext = new ServerSystemContext(m_serverMock.Object);
            m_serverMock.Setup(s => s.DefaultSystemContext).Returns(defSysContext);
        }

        [Test]
        public async Task CreateAddressSpaceHooksUpGetMonitoredItemsAndResendDataAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            GetMonitoredItemsMethodState getMonitoredItems = manager.FindPredefinedNode<GetMonitoredItemsMethodState>(MethodIds.Server_GetMonitoredItems);
            Assert.That(getMonitoredItems, Is.Not.Null, "GetMonitoredItems should exist.");
            Assert.That(((MethodState)getMonitoredItems).OnCall, Is.Not.Null, "GetMonitoredItems OnCall should be wired.");

            // The OutputArguments child must resolve at its well-known
            // instance NodeId (i=11494). The source generator dispatches the
            // singleton-instance child factory when the Add{Child} call's
            // owner is the Server singleton, so the synthesized children
            // pick up the correct well-known NodeIds without a post-hoc
            // override (regression guard for the dead lookup that used to
            // live in ServerNodeManager.CreateAddressSpaceAsync).
            PropertyState getMonitoredItemsOutputArgs = manager.FindPredefinedNode<PropertyState>(
                VariableIds.Server_GetMonitoredItems_OutputArguments);
            Assert.That(getMonitoredItemsOutputArgs, Is.Not.Null,
                "GetMonitoredItems OutputArguments should exist at the well-known instance NodeId.");
            Assert.That(getMonitoredItemsOutputArgs.WrappedValue.IsNull, Is.False, "Output arguments value should be initialized.");

            ResendDataMethodState resendData = manager.FindPredefinedNode<ResendDataMethodState>(MethodIds.Server_ResendData);
            Assert.That(resendData, Is.Not.Null, "ResendData should exist.");
            Assert.That(((MethodState)resendData).OnCall, Is.Not.Null, "ResendData OnCall should be wired.");
        }

        [Test]
        public async Task PublishConformanceUnitsKeepsDeclaredProfilesAndWithdrawsContributedOnesAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            BaseVariableState profiles = manager.FindPredefinedNode<BaseVariableState>(
                VariableIds.Server_ServerCapabilities_ServerProfileArray);
            BaseVariableState units = manager.FindPredefinedNode<BaseVariableState>(
                VariableIds.Server_ServerCapabilities_ConformanceUnits);
            ArrayOf<string> declared = ["urn:profile:declared"];
            profiles.Value = Variant.From(declared);

            await manager.Capabilities.PublishConformanceUnitsAsync(
                [new QualifiedName("Contributed Unit")],
                ["urn:profile:contributed", "urn:profile:declared"]).ConfigureAwait(false);
            string[] first = profiles.Value.TryGetValue(out ArrayOf<string> afterFirst) ? afterFirst.ToArray()! : [];

            await manager.Capabilities.PublishConformanceUnitsAsync([], []).ConfigureAwait(false);
            string[] second = profiles.Value.TryGetValue(out ArrayOf<string> afterSecond) ? afterSecond.ToArray()! : [];

            Assert.That(first, Is.EqualTo(s_declaredAndContributedProfiles));
            Assert.That(second, Is.EqualTo(s_declaredProfiles));
            Assert.That(
                units.Value.TryGetValue(out ArrayOf<QualifiedName> unitsAfter) && unitsAfter.Count == 0,
                Is.True);
        }

        [Test]
        public async Task CreateAddressSpaceDurableSubscriptionsEnabledSetsOnCallAsync()
        {
            var config = new ApplicationConfiguration
            {
                ServerConfiguration = new ServerConfiguration
                {
                    DurableSubscriptionsEnabled = true
                }
            };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            SetSubscriptionDurableMethodState setSubscriptionDurable =
                manager.FindPredefinedNode<SetSubscriptionDurableMethodState>(MethodIds.Server_SetSubscriptionDurable);

            Assert.That(setSubscriptionDurable, Is.Not.Null, "SetSubscriptionDurable should exist.");
            Assert.That(setSubscriptionDurable.OnCall, Is.Not.Null, "SetSubscriptionDurable OnCall method should be wired.");
        }

        [Test]
        public async Task CreateAddressSpaceDurableSubscriptionsDisabledDeletesNodeAsync()
        {
            var config = new ApplicationConfiguration
            {
                ServerConfiguration = new ServerConfiguration
                {
                    DurableSubscriptionsEnabled = false
                }
            };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            SetSubscriptionDurableMethodState setSubscriptionDurable =
                manager.FindPredefinedNode<SetSubscriptionDurableMethodState>(MethodIds.Server_SetSubscriptionDurable);
            Assert.That(setSubscriptionDurable, Is.Null, "SetSubscriptionDurable should not exist.");
        }

        [Test]
        public async Task SetSubscriptionDurableNeedsTheRuntimeSubscriptionManagerAsync()
        {
            var config = new ApplicationConfiguration
            {
                ServerConfiguration = new ServerConfiguration
                {
                    DurableSubscriptionsEnabled = true
                }
            };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            SetSubscriptionDurableMethodState setSubscriptionDurable =
                manager.FindPredefinedNode<SetSubscriptionDurableMethodState>(MethodIds.Server_SetSubscriptionDurable);

            // The service runs on SubscriptionManager; a subscription manager view cannot run it.
            ServiceResultException? exception = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await setSubscriptionDurable.OnCall!(
                    new NodeCallbackContext(manager.SystemContext),
                    setSubscriptionDurable,
                    ObjectIds.Server,
                    1234,
                    100).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(exception!.StatusCode, Is.EqualTo(StatusCodes.BadInternalError));
        }

        [Test]
        public async Task GetMonitoredItemsValidatesSessionAndReturnsItemsAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            var subMock = new Mock<ISubscription>();
            subMock.Setup(s => s.Id).Returns(1234);
            subMock.Setup(s => s.SessionId).Returns(new NodeId(1, 1));
            ArrayOf<uint> serverHandles = [1, 2];
            ArrayOf<uint> clientHandles = [3, 4];
            subMock.Setup(s => s.GetMonitoredItems(out serverHandles, out clientHandles));

            ISubscription outSub = subMock.Object;
            m_subscriptionManagerMock.Setup(m => m.TryGetSubscription(It.IsAny<uint>(), out outSub!)).Returns(true);

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            GetMonitoredItemsMethodState getMonitoredItems = manager.FindPredefinedNode<GetMonitoredItemsMethodState>(MethodIds.Server_GetMonitoredItems);

            var sysContextMock = new Mock<ISessionSystemContext>();
            sysContextMock.Setup(c => c.SessionId).Returns(new NodeId(1, 1));

            ArrayOf<Variant> inputs = [new Variant(1234u)];
            var outputs = new List<Variant> { Variant.Null, Variant.Null };

            ServiceResult result = await getMonitoredItems.InvokeOnCallAsync(
                sysContextMock.Object,
                ObjectIds.Server,
                inputs,
                outputs).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(outputs[0].GetUInt32Array(), Is.EqualTo(serverHandles));
            Assert.That(outputs[1].GetUInt32Array(), Is.EqualTo(clientHandles));

            // Test access denied (different session ID)
            sysContextMock.Setup(c => c.SessionId).Returns(new NodeId(2, 1));
            result = await getMonitoredItems.InvokeOnCallAsync(
                sysContextMock.Object,
                ObjectIds.Server,
                inputs,
                outputs).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        [Test]
        public async Task GetMonitoredItemsInvalidSubscriptionIdReturnsBadSubscriptionIdInvalidAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            ISubscription? outSub = null;
            m_subscriptionManagerMock.Setup(m => m.TryGetSubscription(It.IsAny<uint>(), out outSub!)).Returns(false);

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            GetMonitoredItemsMethodState getMonitoredItems = manager.FindPredefinedNode<GetMonitoredItemsMethodState>(MethodIds.Server_GetMonitoredItems);

            var sysContextMock = new Mock<ISessionSystemContext>();
            ArrayOf<Variant> inputs = [new Variant(1234u)];
            var outputs = new List<Variant> { Variant.Null, Variant.Null };

            ServiceResult result = await getMonitoredItems.InvokeOnCallAsync(
                sysContextMock.Object,
                ObjectIds.Server,
                inputs,
                outputs).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadSubscriptionIdInvalid));
        }

        [Test]
        public async Task ResendDataValidatesAccessBeforeTheSubscriptionManagerAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            var subMock = new Mock<ISubscription>();
            subMock.Setup(s => s.Id).Returns(1234);
            subMock.Setup(s => s.SessionId).Returns(new NodeId(1, 1));

            ISubscription outSub = subMock.Object;
            m_subscriptionManagerMock.Setup(m => m.TryGetSubscription(It.IsAny<uint>(), out outSub!)).Returns(true);

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            ResendDataMethodState resendData = manager.FindPredefinedNode<ResendDataMethodState>(MethodIds.Server_ResendData);

            var reqHeader = new RequestHeader();
            var sessionMock = new Mock<ISession>();
            sessionMock.Setup(s => s.Id).Returns(new NodeId(1, 1));
            var userIdentity = new UserIdentity();
            sessionMock.Setup(s => s.EffectiveIdentity).Returns(userIdentity);

            var opContext = new OperationContext(reqHeader, null!, RequestType.Read, RequestLifetime.None, sessionMock.Object);
            var sysContext = new ServerSystemContext(m_serverMock.Object, opContext);

            ArrayOf<Variant> inputs = [new Variant(1234u)];
            var outputs = new List<Variant>();

            // The access check passed; the resend runs on SubscriptionManager, which a
            // subscription manager view is not.
            ServiceResultException? exception = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await resendData.InvokeOnCallAsync(
                    sysContext,
                    ObjectIds.Server,
                    inputs,
                    outputs).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(exception!.StatusCode, Is.EqualTo(StatusCodes.BadInternalError));

            // Test bad access denied
            sessionMock.Setup(s => s.Id).Returns(new NodeId(2, 1));
            ServiceResult result = await resendData.InvokeOnCallAsync(
                sysContext,
                ObjectIds.Server,
                inputs,
                outputs).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        [Test]
        public async Task ResendDataInvalidSubscriptionIdReturnsBadSubscriptionIdInvalidAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            ISubscription? outSub = null;
            m_subscriptionManagerMock.Setup(m => m.TryGetSubscription(It.IsAny<uint>(), out outSub!)).Returns(false);

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            ResendDataMethodState resendData = manager.FindPredefinedNode<ResendDataMethodState>(MethodIds.Server_ResendData);

            var reqHeader = new RequestHeader();
            var sessionMock = new Mock<ISession>();
            sessionMock.Setup(s => s.Id).Returns(new NodeId(1, 1));
            var userIdentity = new UserIdentity();
            sessionMock.Setup(s => s.EffectiveIdentity).Returns(userIdentity);

            var opContext = new OperationContext(reqHeader, null!, RequestType.Read, RequestLifetime.None, sessionMock.Object);
            var sysContext = new ServerSystemContext(m_serverMock.Object, opContext);

            ArrayOf<Variant> inputs = [new Variant(1234u)];
            var outputs = new List<Variant>();

            ServiceResult result = await resendData.InvokeOnCallAsync(
                sysContext,
                ObjectIds.Server,
                inputs,
                outputs).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadSubscriptionIdInvalid));
        }

        [Test]
        public async Task NodesAreCreatedCorrectlyAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            ServerObjectState serverObj = manager.FindPredefinedNode<ServerObjectState>(ObjectIds.Server);
            Assert.That(serverObj, Is.Not.Null, "Server object should be present.");

            ServerDiagnosticsState serverDiagnostics = manager.FindPredefinedNode<ServerDiagnosticsState>(ObjectIds.Server_ServerDiagnostics);
            Assert.That(serverDiagnostics, Is.Not.Null, "ServerDiagnostics should be present.");

            HistoryServerCapabilitiesState historyCapabilities =
                manager.FindPredefinedNode<HistoryServerCapabilitiesState>(ObjectIds.HistoryServerCapabilities);
            Assert.That(historyCapabilities, Is.Not.Null, "HistoryServerCapabilities should be present.");
        }

        /// <summary>
        /// The capabilities a historian adds are withdrawn with it, also when it was the last. Those
        /// the server configured itself stay.
        /// </summary>
        [Test]
        public async Task HistoryCapabilitiesFollowTheLastHistorianAsync()
        {
            NodeId nodeId = new("History", 2);
            var historian = new Mock<IHistorianProvider>();
            historian.As<IHistorianDataProvider>();
            historian.Setup(h => h.GetCapabilitiesAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(
                    new HistorianNodeCapabilities { ReadRawData = true, MaxReturnDataValues = 50 }));
            using var registry = new HistorianProviderRegistry(new NamespaceTable());
            SetupServerMock(registry);
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            HistoryServerCapabilitiesState capabilities = await manager.Capabilities
                .GetDefaultHistoryCapabilitiesAsync().ConfigureAwait(false);

            capabilities.AccessHistoryDataCapability!.Value = false;
            capabilities.ReplaceDataCapability!.Value = true;
            capabilities.MaxReturnDataValues!.Value = 73;
            await PublishAsync().ConfigureAwait(false);
            AssertPublished(data: false, replace: true, limit: 73);

            registry.RegisterForNode(nodeId, historian.Object);
            await PublishAsync().ConfigureAwait(false);
            AssertPublished(data: true, replace: true, limit: 50);

            // the server changes its own values while the historian adds to them.
            capabilities.ReplaceDataCapability.Value = false;
            capabilities.MaxReturnDataValues.Value = 40;
            await PublishAsync().ConfigureAwait(false);
            AssertPublished(data: true, replace: false, limit: 40);

            capabilities.ReplaceDataCapability.Value = true;
            capabilities.MaxReturnDataValues.Value = 60;
            await PublishAsync().ConfigureAwait(false);
            AssertPublished(data: true, replace: true, limit: 50);

            Assert.That(registry.UnregisterForNode(nodeId), Is.True);
            await PublishAsync().ConfigureAwait(false);
            AssertPublished(data: false, replace: true, limit: 60);

            // the server decides for what the historian adds already.
            registry.RegisterForNode(nodeId, historian.Object);
            await PublishAsync().ConfigureAwait(false);

            // a status is no decision for the value the node shows.
            capabilities.AccessHistoryDataCapability.StatusCode = StatusCodes.UncertainInitialValue;
            capabilities.MaxReturnDataValues.StatusCode = StatusCodes.UncertainInitialValue;
            await PublishAsync().ConfigureAwait(false);
            Assert.That(registry.UnregisterForNode(nodeId), Is.True);
            await PublishAsync().ConfigureAwait(false);
            AssertPublished(data: false, replace: true, limit: 60);
            registry.RegisterForNode(nodeId, historian.Object);
            await PublishAsync().ConfigureAwait(false);
            capabilities.AccessHistoryDataCapability.Value = true;
            capabilities.MaxReturnDataValues.Value = 50;
            await PublishAsync().ConfigureAwait(false);
            AssertPublished(data: true, replace: true, limit: 50);
            Assert.That(registry.UnregisterForNode(nodeId), Is.True);
            await PublishAsync().ConfigureAwait(false);
            AssertPublished(data: true, replace: true, limit: 50);

            async Task PublishAsync()
            {
                await manager.Capabilities.GetDefaultHistoryCapabilitiesAsync().ConfigureAwait(false);
            }

            void AssertPublished(bool data, bool replace, uint limit)
            {
                Assert.That(capabilities.AccessHistoryDataCapability!.Value, Is.EqualTo(data));
                Assert.That(capabilities.ReplaceDataCapability!.Value, Is.EqualTo(replace));
                Assert.That(capabilities.MaxReturnDataValues!.Value, Is.EqualTo(limit));
            }
        }

        /// <summary>
        /// What a historian changes is reported once all of it is published. The observers can use the
        /// address space, and one that fails does not leave the Server object outdated.
        /// </summary>
        [Test]
        public async Task ChangesOfTheHistoryCapabilitiesAreReportedAsync()
        {
            var historian = new Mock<IHistorianProvider>();
            historian.As<IHistorianEventProvider>();
            historian.Setup(h => h.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            historian.Setup(h => h.GetCapabilitiesAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(
                    new HistorianNodeCapabilities { ReadEventHistory = true, MaxReturnEventValues = 50 }));
            using var registry = new HistorianProviderRegistry(new NamespaceTable());
            SetupServerMock(registry);
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            await manager.Capabilities.UpdateServerEventNotifierAsync().ConfigureAwait(false);
            HistoryServerCapabilitiesState capabilities = await manager.Capabilities
                .GetDefaultHistoryCapabilitiesAsync().ConfigureAwait(false);
            ServerObjectState server = manager.FindPredefinedNode<ServerObjectState>(ObjectIds.Server)!;
            uint before = capabilities.MaxReturnEventValues!.Value;

            var reported = new List<(bool Events, uint Limit)>();
            capabilities.AccessHistoryEventsCapability!.OnStateChangedAsync = ObserveAsync;
            capabilities.MaxReturnEventValues.OnStateChangedAsync = ObserveAsync;
            var notifiers = new List<byte>();
            server.OnStateChanged = (_, _, changes) =>
            {
                Assert.That(changes.HasFlag(NodeStateChangeMasks.NonValue), Is.True);
                notifiers.Add(server.EventNotifier);
            };

            registry.RegisterForNode(ObjectIds.Server, historian.Object);
            await UpdateAsync().ConfigureAwait(false);
            await UpdateAsync().ConfigureAwait(false);
            Assert.That(reported, Is.EqualTo(new[] { (true, 50u), (true, 50u) }));
            Assert.That(notifiers, Has.Count.EqualTo(1));
            Assert.That(notifiers[0] & EventNotifiers.HistoryRead, Is.Not.Zero);

            Assert.That(registry.UnregisterForNode(ObjectIds.Server), Is.True);
            capabilities.AccessHistoryEventsCapability.OnStateChangedAsync = null;
            capabilities.MaxReturnEventValues.OnStateChangedAsync = (_, _, _, _) => throw new InvalidOperationException("Busy.");
            await Assert.ThrowsAsync<InvalidOperationException>(UpdateAsync).ConfigureAwait(false);
            Assert.That(capabilities.MaxReturnEventValues.Value, Is.EqualTo(before));
            Assert.That(server.EventNotifier & EventNotifiers.HistoryRead, Is.Zero);
            Assert.That(notifiers, Has.Count.EqualTo(2));
            Assert.That(notifiers[1] & EventNotifiers.HistoryRead, Is.Zero);

            Task UpdateAsync()
            {
                return manager.Capabilities.UpdateServerEventNotifierAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            }

            async ValueTask ObserveAsync(
                ISystemContext context, NodeState node, NodeStateChangeMasks changes, CancellationToken cancellationToken)
            {
                reported.Add((
                    capabilities.AccessHistoryEventsCapability!.Value, capabilities.MaxReturnEventValues!.Value));
                await manager.Capabilities.GetDefaultHistoryCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The disposal waits for an observer of the capabilities, which can use the address space until it
        /// returns.
        /// </summary>
        [Test]
        public async Task DisposalWaitsForTheObserversOfTheHistoryCapabilitiesAsync([Values] bool isUpdate)
        {
            var historian = new Mock<IHistorianProvider>();
            historian.As<IHistorianEventProvider>();
            historian.Setup(h => h.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            historian.Setup(h => h.GetCapabilitiesAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(
                    new HistorianNodeCapabilities { ReadEventHistory = true, MaxReturnEventValues = 50 }));
            using var registry = new HistorianProviderRegistry(new NamespaceTable());
            SetupServerMock(registry);
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            HistoryServerCapabilitiesState capabilities = await manager.Capabilities
                .GetDefaultHistoryCapabilitiesAsync().ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ServerObjectState? found = null;
            capabilities.MaxReturnEventValues!.OnStateChangedAsync = async (_, _, _, cancellationToken) =>
            {
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
                await manager.Capabilities.GetDefaultHistoryCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
                found = manager.FindPredefinedNode<ServerObjectState>(ObjectIds.Server);
            };
            registry.RegisterForNode(ObjectIds.Server, historian.Object);

            Task report = isUpdate
                ? manager.Capabilities.UpdateServerEventNotifierAsync().AsTask()
                : manager.Capabilities.GetDefaultHistoryCapabilitiesAsync().AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            Task disposal = manager.DisposeAsync().AsTask();
            try
            {
                await Task.Delay(200).ConfigureAwait(false);
                Assert.That(disposal.IsCompleted, Is.False);
            }
            finally
            {
                release.SetResult(true);
            }

            await report.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            await disposal.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            Assert.That(found, Is.Not.Null);
        }

        /// <summary>
        /// A change of the capabilities reaches its observers, also when the observer of another one or the
        /// historian of the Server object fails. The caller learns of the failure.
        /// </summary>
        [Test]
        public async Task HistoryCapabilitiesAreReportedDespiteAFailureAsync()
        {
            bool isServerHistorianBusy = false;
            var historian = new Mock<IHistorianProvider>();
            historian.As<IHistorianEventProvider>();
            historian.Setup(h => h.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(() => isServerHistorianBusy
                    ? throw new InvalidOperationException("The historian is busy.")
                    : new ValueTask<bool>(true));
            historian.Setup(h => h.GetCapabilitiesAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(
                    new HistorianNodeCapabilities { ReadEventHistory = true, InsertEvent = true, MaxReturnEventValues = 50 }));
            using var registry = new HistorianProviderRegistry(new NamespaceTable());
            SetupServerMock(registry);
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            await manager.Capabilities.UpdateServerEventNotifierAsync().ConfigureAwait(false);
            HistoryServerCapabilitiesState capabilities = await manager.Capabilities
                .GetDefaultHistoryCapabilitiesAsync().ConfigureAwait(false);
            BaseVariableState[] changing =
            [
                capabilities.AccessHistoryEventsCapability!,
                capabilities.InsertEventCapability!,
                capabilities.MaxReturnEventValues!
            ];
            var reported = new List<BaseVariableState>();
            var failing = new List<BaseVariableState>();
            foreach (BaseVariableState property in changing)
            {
                property.OnStateChanged = (_, _, _) =>
                {
                    if (failing.Contains(property))
                    {
                        throw new InvalidOperationException("The observer is busy.");
                    }
                    reported.Add(property);
                };
            }

            // each of the observers fails in turn, so the order of the reports does not matter.
            foreach (BaseVariableState property in changing)
            {
                failing.Add(property);
                Change();
                await Assert.ThrowsAsync<InvalidOperationException>(UpdateAsync).ConfigureAwait(false);
                Assert.That(reported, Is.EquivalentTo(changing.Where(other => other != property)));

                // the change stays pending for the observer that failed.
                failing.Clear();
                reported.Clear();
                await UpdateAsync().ConfigureAwait(false);
                Assert.That(reported, Is.EqualTo(new[] { property }));
                reported.Clear();
            }

            // more than one fails.
            failing.AddRange(changing);
            Change();
            AggregateException? failures = await Assert.ThrowsAsync<AggregateException>(UpdateAsync).ConfigureAwait(false);
            Assert.That(failures!.InnerExceptions, Has.Count.EqualTo(changing.Length));
            failing.Clear();
            await UpdateAsync().ConfigureAwait(false);
            reported.Clear();

            // the historian is registered again, and does not answer for the Server object.
            isServerHistorianBusy = true;
            Change();
            await Assert.ThrowsAsync<InvalidOperationException>(UpdateAsync).ConfigureAwait(false);
            Assert.That(reported, Is.EquivalentTo(changing));

            // the caller learns of both failures.
            Change();
            await UpdateAsync().ConfigureAwait(false);
            failing.Add(changing[0]);
            Change();
            AggregateException? both = await Assert.ThrowsAsync<AggregateException>(UpdateAsync).ConfigureAwait(false);
            Assert.That(both!.InnerExceptions, Has.Count.EqualTo(2));
            Assert.That(both.InnerExceptions[0].Message, Is.EqualTo("The historian is busy."));
            Assert.That(both.InnerExceptions[1].Message, Is.EqualTo("The observer is busy."));

            void Change()
            {
                if (!registry.UnregisterForNode(ObjectIds.Server))
                {
                    registry.RegisterForNode(ObjectIds.Server, historian.Object);
                }
            }

            Task UpdateAsync()
            {
                return manager.Capabilities.UpdateServerEventNotifierAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        [Test]
        public async Task StandardAlarmDeclarationsRetainMandatoryModellingRulesAsync()
        {
            var config = new ApplicationConfiguration
            {
                ServerConfiguration = new ServerConfiguration()
            };
            SetupServerMock();

            using var manager = new ServerNodeManager(
                m_serverMock.Object.AsNodeProviderContext(),
                config,
                NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            BaseInstanceState expirationDate = manager.FindPredefinedNode<BaseInstanceState>(
                VariableIds.CertificateExpirationAlarmType_ExpirationDate);
            BaseInstanceState trustListId = manager.FindPredefinedNode<BaseInstanceState>(
                VariableIds.TrustListOutOfDateAlarmType_TrustListId);

            Assert.Multiple(() =>
            {
                Assert.That(expirationDate, Is.Not.Null);
                Assert.That(
                    expirationDate.ModellingRuleId,
                    Is.EqualTo(ObjectIds.ModellingRule_Mandatory));
                Assert.That(trustListId, Is.Not.Null);
                Assert.That(
                    trustListId.ModellingRuleId,
                    Is.EqualTo(ObjectIds.ModellingRule_Mandatory));
            });
        }

        [Test]
        public async Task SetDiagnosticsEnabledAsyncSameStateDoesNothingAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            // By default DiagnosticsEnabled is true
            Assert.That(manager.Diagnostics.DiagnosticsEnabled, Is.True);

            await manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, true).ConfigureAwait(false);

            // Should remain true without side effects
            Assert.That(manager.Diagnostics.DiagnosticsEnabled, Is.True);
        }

        [Test]
        public async Task SetDiagnosticsEnabledAsyncWhenDisabledDeletesNodesAndStopsTimerAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            // Setup a mock update callback
            static ServiceResult UpdateCallback(ISystemContext ctx, NodeState node, ref Variant value) => ServiceResult.Good;

            // Add a mock session to verify deletion path
            var sessionDiag = new SessionDiagnosticsDataType { SessionName = "TestSession" };
            var sessionSecDiag = new SessionSecurityDiagnosticsDataType();

            NodeId sessionId = await manager.Diagnostics.CreateSessionDiagnosticsAsync(
                manager.SystemContext,
                sessionDiag,
                UpdateCallback,
                sessionSecDiag,
                UpdateCallback).ConfigureAwait(false);

            Assert.That(sessionId.IsNull, Is.False);

            // Add a mock subscription to verify deletion path
            var subDiag = new SubscriptionDiagnosticsDataType { SubscriptionId = 1, SessionId = sessionId };
            NodeId subId = await manager.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                manager.SystemContext,
                subDiag,
                UpdateCallback).ConfigureAwait(false);

            Assert.That(subId.IsNull, Is.False);

            // Check node exists before deleting
            SessionDiagnosticsObjectState sessionNodeBefore = manager.FindPredefinedNode<SessionDiagnosticsObjectState>(sessionId);
            Assert.That(sessionNodeBefore, Is.Not.Null);

            SubscriptionDiagnosticsState subNodeBefore = manager.FindPredefinedNode<SubscriptionDiagnosticsState>(subId);
            Assert.That(subNodeBefore, Is.Not.Null);

            // Act: Disable diagnostics
            await manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, false).ConfigureAwait(false);

            Assert.That(manager.Diagnostics.DiagnosticsEnabled, Is.False);

            // Verifying the nodes have been removed from the PredefinedNodes is a strong indicator DeleteNodeAsync was called
            SessionDiagnosticsObjectState sessionNodeAfter = manager.FindPredefinedNode<SessionDiagnosticsObjectState>(sessionId);
            Assert.That(sessionNodeAfter, Is.Null, "Session node should be deleted.");

            // Also check subscription diagnostics array was updated / removed
            SubscriptionDiagnosticsState subNodeAfter = manager.FindPredefinedNode<SubscriptionDiagnosticsState>(subId);
            Assert.That(subNodeAfter, Is.Null, "Subscription node should be deleted.");
        }

        [Test]
        public async Task SetDiagnosticsEnabledAsyncWhenEnabledClearsArraysAndStartsScanAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            static ServiceResult UpdateCallback(ISystemContext ctx, NodeState node, ref Variant value) => ServiceResult.Good;
            await manager.Diagnostics.CreateServerDiagnosticsAsync(
                    manager.SystemContext,
                    new ServerDiagnosticsSummaryDataType(),
                    UpdateCallback,
                    CancellationToken.None)
                .ConfigureAwait(false);

            // start disabled
            await manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, false).ConfigureAwait(false);
            Assert.That(manager.Diagnostics.DiagnosticsEnabled, Is.False);

            // Act: Enable diagnostics
            await manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, true).ConfigureAwait(false);

            Assert.That(manager.Diagnostics.DiagnosticsEnabled, Is.True);

            // Verify arrays. Following SetDiagnosticsEnabledAsync(true), DoScan(true) is called.
            // Empty sessions and subscriptions will result in empty arrays and 'Good' StatusCodes.
            ServerDiagnosticsState serverDiagnostics = manager.FindPredefinedNode<ServerDiagnosticsState>(ObjectIds.Server_ServerDiagnostics);
            Assert.That(serverDiagnostics, Is.Not.Null);

            if (serverDiagnostics.SamplingIntervalDiagnosticsArray != null)
            {
                // Sampling interval diagnostics are not collected; the array is empty but readable.
                Assert.That(serverDiagnostics.SamplingIntervalDiagnosticsArray.StatusCode.Code,
                    Is.EqualTo(StatusCodes.Good));
                Assert.That(serverDiagnostics.SamplingIntervalDiagnosticsArray.Value, Is.Empty);
            }
            Assert.That(serverDiagnostics.SubscriptionDiagnosticsArray?.StatusCode.Code, Is.EqualTo(StatusCodes.Good));

            // The rest are populated with empty arrays due to no sessions in test
            if (serverDiagnostics.SubscriptionDiagnosticsArray != null)
            {
                Assert.That(serverDiagnostics.SubscriptionDiagnosticsArray.Value, Is.Empty);
            }
            if (serverDiagnostics.SessionsDiagnosticsSummary?.SessionDiagnosticsArray != null)
            {
                Assert.That(serverDiagnostics.SessionsDiagnosticsSummary.SessionDiagnosticsArray.Value, Is.Empty);
            }
            if (serverDiagnostics.SessionsDiagnosticsSummary?.SessionSecurityDiagnosticsArray != null)
            {
                Assert.That(serverDiagnostics.SessionsDiagnosticsSummary.SessionSecurityDiagnosticsArray.Value, Is.Empty);
            }

            ServerDiagnosticsSummaryState serverDiagSummary =
                manager.FindPredefinedNode<ServerDiagnosticsSummaryState>(VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary);
            Assert.That(serverDiagSummary, Is.Not.Null);
            Assert.That(serverDiagSummary.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task SetDiagnosticsEnabledAsyncToggleHidesAndRestoresDiagnosticsAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            static ServiceResult SummaryCallback(ISystemContext ctx, NodeState node, ref Variant value)
            {
                value = Variant.FromStructure(new ServerDiagnosticsSummaryDataType { CumulatedSessionCount = 7 });
                return ServiceResult.Good;
            }
            static ServiceResult UpdateCallback(ISystemContext ctx, NodeState node, ref Variant value) => ServiceResult.Good;

            await manager.Diagnostics.CreateServerDiagnosticsAsync(
                manager.SystemContext,
                new ServerDiagnosticsSummaryDataType(),
                SummaryCallback,
                CancellationToken.None).ConfigureAwait(false);

            NodeId liveSessionId = await manager.Diagnostics.CreateSessionDiagnosticsAsync(
                manager.SystemContext,
                new SessionDiagnosticsDataType { SessionName = "LiveSession" },
                UpdateCallback,
                new SessionSecurityDiagnosticsDataType(),
                UpdateCallback).ConfigureAwait(false);
            NodeId subscriptionId = await manager.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                manager.SystemContext,
                new SubscriptionDiagnosticsDataType { SubscriptionId = 42, SessionId = liveSessionId },
                UpdateCallback).ConfigureAwait(false);

            BaseVariableState cumulatedSessionCount = manager.FindPredefinedNode<BaseVariableState>(
                VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary_CumulatedSessionCount);
            Assert.That(ReadValue(manager, cumulatedSessionCount).StatusCode, Is.EqualTo(StatusCodes.Good));

            // Act: disable
            await manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, false).ConfigureAwait(false);

            DataValue disabledValue = ReadValue(manager, cumulatedSessionCount);
            Assert.That(disabledValue.StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));
            Assert.That(disabledValue.WrappedValue.IsNull, Is.True);
            ServerDiagnosticsState serverDiagnostics = manager.FindPredefinedNode<ServerDiagnosticsState>(ObjectIds.Server_ServerDiagnostics);
            Assert.That(
                ReadValue(manager, serverDiagnostics.SubscriptionDiagnosticsArray!).StatusCode,
                Is.EqualTo(StatusCodes.BadNotReadable));
            Assert.That(manager.FindPredefinedNode<NodeState>(liveSessionId), Is.Null);
            Assert.That(manager.FindPredefinedNode<NodeState>(subscriptionId), Is.Null);

            // a session created while disabled gets an id but no node.
            NodeId laterSessionId = await manager.Diagnostics.CreateSessionDiagnosticsAsync(
                manager.SystemContext,
                new SessionDiagnosticsDataType { SessionName = "LaterSession" },
                UpdateCallback,
                new SessionSecurityDiagnosticsDataType(),
                UpdateCallback).ConfigureAwait(false);
            Assert.That(laterSessionId.IsNull, Is.False);
            Assert.That(manager.FindPredefinedNode<NodeState>(laterSessionId), Is.Null);

            // Act: enable
            await manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, true).ConfigureAwait(false);

            DataValue enabledValue = ReadValue(manager, cumulatedSessionCount);
            Assert.That(enabledValue.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(enabledValue.WrappedValue.GetUInt32(), Is.EqualTo(7));

            SessionDiagnosticsObjectState liveSession = manager.FindPredefinedNode<SessionDiagnosticsObjectState>(liveSessionId);
            SessionDiagnosticsObjectState laterSession = manager.FindPredefinedNode<SessionDiagnosticsObjectState>(laterSessionId);
            Assert.That(liveSession, Is.Not.Null, "The live session node is restored with its NodeId.");
            Assert.That(laterSession, Is.Not.Null, "The session created while disabled gets its node.");
            Assert.That(liveSession.SessionDiagnostics, Is.Not.Null);
            Assert.That(liveSession.SessionDiagnostics.NodeId.IsNull, Is.False);
            Assert.That(manager.FindPredefinedNode<SubscriptionDiagnosticsState>(subscriptionId), Is.Not.Null);

            SessionsDiagnosticsSummaryState summary = manager.FindPredefinedNode<SessionsDiagnosticsSummaryState>(
                ObjectIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary);
            var references = new List<IReference>();
            summary.GetReferences(manager.SystemContext, references, ReferenceTypeIds.HasComponent, false);
            Assert.That(
                references.Select(r => (NodeId)r.TargetId),
                Is.SupersetOf([liveSessionId, laterSessionId]));
            Assert.That(
                references.Count(r => (NodeId)r.TargetId == liveSessionId),
                Is.EqualTo(1),
                "The summary must not reference a session twice.");

            // deleting the restored nodes still works.
            await manager.Diagnostics.DeleteSubscriptionDiagnosticsAsync(manager.SystemContext, subscriptionId).ConfigureAwait(false);
            await manager.Diagnostics.DeleteSessionDiagnosticsAsync(manager.SystemContext, liveSessionId).ConfigureAwait(false);
            Assert.That(manager.FindPredefinedNode<NodeState>(subscriptionId), Is.Null);
            Assert.That(manager.FindPredefinedNode<NodeState>(liveSessionId), Is.Null);
        }

        /// <summary>
        /// Part 5 §6.3.3: enabling the collection again restores an entry per subscription, also
        /// for the subscriptions created while the collection was disabled.
        /// </summary>
        [Test]
        public async Task SubscriptionCreatedWhileDisabledGetsDiagnosticsWhenEnabledAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            static ServiceResult UpdateCallback(ISystemContext ctx, NodeState node, ref Variant value) => ServiceResult.Good;

            NodeId sessionId = await manager.Diagnostics.CreateSessionDiagnosticsAsync(
                manager.SystemContext,
                new SessionDiagnosticsDataType { SessionName = "Session" },
                UpdateCallback,
                new SessionSecurityDiagnosticsDataType(),
                UpdateCallback).ConfigureAwait(false);

            await manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, false).ConfigureAwait(false);

            // created while disabled: the id is assigned, the node is not in the address space.
            NodeId subscriptionId = await manager.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                manager.SystemContext,
                new SubscriptionDiagnosticsDataType { SubscriptionId = 43, SessionId = sessionId },
                UpdateCallback).ConfigureAwait(false);
            NodeId deletedSubscriptionId = await manager.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                manager.SystemContext,
                new SubscriptionDiagnosticsDataType { SubscriptionId = 44, SessionId = sessionId },
                UpdateCallback).ConfigureAwait(false);
            Assert.That(subscriptionId.IsNull, Is.False);
            Assert.That(deletedSubscriptionId.IsNull, Is.False);
            Assert.That(subscriptionId, Is.Not.EqualTo(deletedSubscriptionId));
            Assert.That(manager.FindPredefinedNode<NodeState>(subscriptionId), Is.Null);

            // deleted while disabled: the registration is removed.
            await manager.Diagnostics.DeleteSubscriptionDiagnosticsAsync(manager.SystemContext, deletedSubscriptionId)
                .ConfigureAwait(false);

            await manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, true).ConfigureAwait(false);

            SubscriptionDiagnosticsState subscriptionNode =
                manager.FindPredefinedNode<SubscriptionDiagnosticsState>(subscriptionId);
            Assert.That(subscriptionNode, Is.Not.Null, "The subscription created while disabled gets its node.");
            Assert.That(manager.FindPredefinedNode<NodeState>(deletedSubscriptionId), Is.Null);

            SubscriptionDiagnosticsArrayState serverArray = manager.FindPredefinedNode<SubscriptionDiagnosticsArrayState>(
                VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray);
            var references = new List<IReference>();
            serverArray.GetReferences(manager.SystemContext, references, ReferenceTypeIds.HasComponent, false);
            Assert.That(references.Select(r => (NodeId)r.TargetId), Has.Member(subscriptionId));
            Assert.That(references.Select(r => (NodeId)r.TargetId), Has.No.Member(deletedSubscriptionId));

            SessionDiagnosticsObjectState sessionNode = manager.FindPredefinedNode<SessionDiagnosticsObjectState>(sessionId);
            Assert.That(sessionNode, Is.Not.Null);
            var sessionArray = (BaseVariableState?)sessionNode.FindChild(
                manager.SystemContext,
                QualifiedName.From(BrowseNames.SubscriptionDiagnosticsArray));
            Assert.That(sessionArray, Is.Not.Null);
            references.Clear();
            sessionArray!.GetReferences(manager.SystemContext, references, ReferenceTypeIds.HasComponent, false);
            Assert.That(references.Select(r => (NodeId)r.TargetId), Has.Member(subscriptionId));

            // deleting the node restored from the registration still works.
            await manager.Diagnostics.DeleteSubscriptionDiagnosticsAsync(manager.SystemContext, subscriptionId).ConfigureAwait(false);
            Assert.That(manager.FindPredefinedNode<NodeState>(subscriptionId), Is.Null);
        }

        [Test]
        public async Task SetDiagnosticsEnabledAsyncEnableDuringDisableKeepsRestoredNodesAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            // make the removal of the dynamic nodes asynchronous, as it is on a running server.
            var slowNodeManager = new Mock<IMasterNodeManager>();
            slowNodeManager.Setup(m => m.RemoveReferencesAsync(It.IsAny<List<LocalReference>>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask(Task.Delay(50)));
            m_serverMock.Setup(s => s.NodeManager).Returns(slowNodeManager.Object);

            static ServiceResult UpdateCallback(ISystemContext ctx, NodeState node, ref Variant value) => ServiceResult.Good;
            var sessionIds = new List<NodeId>();
            for (int ii = 0; ii < 3; ii++)
            {
                sessionIds.Add(await manager.Diagnostics.CreateSessionDiagnosticsAsync(
                    manager.SystemContext,
                    new SessionDiagnosticsDataType { SessionName = "RacingSession" + ii },
                    UpdateCallback,
                    new SessionSecurityDiagnosticsDataType(),
                    UpdateCallback).ConfigureAwait(false));
            }

            // the enable starts while the disable still has to delete the session node; it must
            // run after the disable has finished and leave the restored node in place.
            ValueTask disable = manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, false);
            ValueTask enable = manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, true);
            await disable.ConfigureAwait(false);
            await enable.ConfigureAwait(false);

            Assert.That(manager.Diagnostics.DiagnosticsEnabled, Is.True);
            foreach (NodeId sessionId in sessionIds)
            {
                Assert.That(
                    manager.FindPredefinedNode<SessionDiagnosticsObjectState>(sessionId),
                    Is.Not.Null,
                    "A disable that finishes after the enable started must not delete the restored nodes.");
            }
        }

        private static DataValue ReadValue(ServerNodeManager manager, NodeState node)
        {
            var value = new DataValue();
            ServiceResult result = node.ReadAttribute(
                manager.SystemContext,
                Attributes.Value,
                default,
                default,
                ref value);
            return ServiceResult.IsBad(result) ? DataValue.FromStatusCode(result.StatusCode) : value;
        }

        [Test]
        public async Task CreateServerDiagnosticsAsyncWiresUpHandlersAndPerformsActionsAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            static ServiceResult UpdateCallback(ISystemContext ctx, NodeState node, ref Variant value) => ServiceResult.Good;
            await manager.Diagnostics.CreateServerDiagnosticsAsync(
                manager.SystemContext,
                new ServerDiagnosticsSummaryDataType(),
                UpdateCallback,
                CancellationToken.None).ConfigureAwait(false);

            // 1. Verify ServerDiagnosticsSummaryState
            ServerDiagnosticsSummaryState summaryNode = manager.FindPredefinedNode<ServerDiagnosticsSummaryState>(
VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary);
            Assert.That(summaryNode, Is.Not.Null);
            Assert.That(summaryNode.OnReadUserRolePermissions, Is.Not.Null,
                "OnReadUserRolePermissions should be wired on ServerDiagnosticsSummary.");

            // Test OnReadUserRolePermissions (Non-admin context -> PermissionType.None)
            ArrayOf<RolePermissionType> permissions = default;
            ServiceResult result = summaryNode.OnReadUserRolePermissions(manager.SystemContext, summaryNode, ref permissions);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(permissions.IsNull, Is.False);
            Assert.That(permissions.Count, Is.GreaterThan(0));
            Assert.That(permissions[0].Permissions, Is.EqualTo((uint)PermissionType.None));

            // 2. Verify SessionDiagnosticsArrayState
            SessionDiagnosticsArrayState sessionArrayNode = manager.FindPredefinedNode<SessionDiagnosticsArrayState>(
VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray);
            Assert.That(sessionArrayNode, Is.Not.Null);
            Assert.That(sessionArrayNode.ValueSource, Is.InstanceOf<CallbackValueSource>(),
                "A read callback should be wired on SessionDiagnosticsArray.");
            Assert.That(sessionArrayNode.OnReadUserRolePermissions, Is.Not.Null,
                "OnReadUserRolePermissions should be wired on SessionDiagnosticsArray.");

            manager.Diagnostics.ForceDiagnosticsScan();
            Variant arrayValue = default;
            (result, arrayValue) = await sessionArrayNode.InvokeValueReadAsync(manager.SystemContext).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(arrayValue.IsNull, Is.False); // Depends on Variant.FromStructure

            // 3. Verify SessionSecurityDiagnosticsArrayState
            SessionSecurityDiagnosticsArrayState sessionSecurityArrayNode = manager.FindPredefinedNode<SessionSecurityDiagnosticsArrayState>(
VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionSecurityDiagnosticsArray);
            Assert.That(sessionSecurityArrayNode, Is.Not.Null);
            Assert.That(sessionSecurityArrayNode.ValueSource, Is.InstanceOf<CallbackValueSource>(),
                "A read callback should be wired on SessionSecurityDiagnosticsArray.");
            Assert.That(sessionSecurityArrayNode.OnReadUserRolePermissions, Is.Not.Null,
                "OnReadUserRolePermissions should be wired on SessionSecurityDiagnosticsArray.");

            manager.Diagnostics.ForceDiagnosticsScan();
            arrayValue = default;
            (result, arrayValue) = await sessionSecurityArrayNode.InvokeValueReadAsync(
                manager.SystemContext).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(arrayValue.IsNull, Is.False);

            // 4. Verify SubscriptionDiagnosticsArrayState
            SubscriptionDiagnosticsArrayState subArrayNode = manager.FindPredefinedNode<SubscriptionDiagnosticsArrayState>(
VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray);
            Assert.That(subArrayNode, Is.Not.Null);
            Assert.That(subArrayNode.ValueSource, Is.InstanceOf<CallbackValueSource>(),
                "A read callback should be wired on SubscriptionDiagnosticsArray.");
            Assert.That(subArrayNode.OnReadUserRolePermissions, Is.Not.Null,
                "OnReadUserRolePermissions should be wired on SubscriptionDiagnosticsArray.");

            manager.Diagnostics.ForceDiagnosticsScan();
            arrayValue = default;
            (result, arrayValue) = await subArrayNode.InvokeValueReadAsync(manager.SystemContext).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(arrayValue.IsNull, Is.False);
        }

        [Test]
        public async Task ReadUserRolePermissionsAdminAndSessionHandlingAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            static ServiceResult UpdateCallback(ISystemContext ctx, NodeState node, ref Variant value) => ServiceResult.Good;

            // 1. Create server and session diagnostics
            await manager.Diagnostics.CreateServerDiagnosticsAsync(
                manager.SystemContext,
                new ServerDiagnosticsSummaryDataType(),
                UpdateCallback,
                CancellationToken.None).ConfigureAwait(false);

            var initialSessionId = new NodeId(1234, 1);
            var sessionDiag = new SessionDiagnosticsDataType { SessionName = "TestSession", SessionId = initialSessionId };
            var sessionSecDiag = new SessionSecurityDiagnosticsDataType { SessionId = initialSessionId };

            NodeId sessionId = await manager.Diagnostics.CreateSessionDiagnosticsAsync(
                manager.SystemContext,
                sessionDiag,
                UpdateCallback,
                sessionSecDiag,
                UpdateCallback).ConfigureAwait(false);

            // Get nodes for permissions testing
            ServerDiagnosticsSummaryState summaryNode =
                manager.FindPredefinedNode<ServerDiagnosticsSummaryState>(VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary);
            SessionDiagnosticsObjectState sessionObjectNode = manager.FindPredefinedNode<SessionDiagnosticsObjectState>(sessionId);

            Assert.That(summaryNode, Is.Not.Null);
            Assert.That(sessionObjectNode, Is.Not.Null);
            Assert.That(summaryNode.OnReadUserRolePermissions, Is.Not.Null);
            Assert.That(sessionObjectNode.OnReadUserRolePermissions, Is.Not.Null);

            // 2. Test Context: Admin
            var identity = new UserIdentity("admin", []);
            Role[] roles = [Role.SecurityAdmin];
            var namespaces = new NamespaceTable();
            namespaces.Append(Ua.Namespaces.OpcUa);
            var roleIdentity = new RoleBasedIdentity(identity, roles, namespaces);

            var endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.SignAndEncrypt };
            var channelContext = new SecureChannelContext(
                "1",
                endpoint,
                RequestEncoding.Binary,
                clientChannelCertificate: null,
                serverChannelCertificate: null,
                channelThumbprint: null);
            var reqHeader = new RequestHeader();

            var sessionMock = new Mock<ISession>();
            sessionMock.Setup(s => s.Id).Returns(new NodeId(9999, 1)); // Different from sessionId to test admin overrides
            sessionMock.Setup(s => s.EffectiveIdentity).Returns(roleIdentity);

            var opContextAdmin = new OperationContext(reqHeader, channelContext, RequestType.Read, RequestLifetime.None, sessionMock.Object);
            var adminContext = new ServerSystemContext(m_serverMock.Object, opContextAdmin);

            ArrayOf<RolePermissionType> permissionsAdmin = default;
            summaryNode.OnReadUserRolePermissions(adminContext, summaryNode, ref permissionsAdmin);
            Assert.That(permissionsAdmin.IsNull, Is.False);
            Assert.That(permissionsAdmin.Count, Is.GreaterThan(0));
            Assert.That(permissionsAdmin[0].Permissions, Is.Not.EqualTo((uint)PermissionType.None),
                "Admin should have permissions on summary");

            permissionsAdmin = default;
            sessionObjectNode.OnReadUserRolePermissions(adminContext, sessionObjectNode, ref permissionsAdmin);
            Assert.That(permissionsAdmin.IsNull, Is.False);
            Assert.That(permissionsAdmin[0].Permissions, Is.Not.EqualTo((uint)PermissionType.None),
                "Admin should have permissions on any session");

            // 3. Test Context: Session Owner (Non-Admin)
            var normalIdentity = new UserIdentity("owner", []);
            var normalRoleIdentity = new RoleBasedIdentity(normalIdentity, [Role.AuthenticatedUser], namespaces);

            var sessionOwnerMock = new Mock<ISession>();
            sessionOwnerMock.Setup(s => s.Id).Returns(sessionId); // Same as sessionId
            sessionOwnerMock.Setup(s => s.EffectiveIdentity).Returns(normalRoleIdentity);

            var opContextOwner = new OperationContext(
                reqHeader, channelContext, RequestType.Read, RequestLifetime.None, sessionOwnerMock.Object);
            var ownerContext = new ServerSystemContext(m_serverMock.Object, opContextOwner);

            ArrayOf<RolePermissionType> permissionsOwner = default;
            summaryNode.OnReadUserRolePermissions(ownerContext, summaryNode, ref permissionsOwner);
            Assert.That(permissionsOwner.IsNull, Is.False);
            Assert.That(permissionsOwner[0].Permissions, Is.EqualTo((uint)PermissionType.None),
                "Non-admin owner should NOT have overall summary permissions");

            permissionsOwner = default;
            sessionObjectNode.OnReadUserRolePermissions(ownerContext, sessionObjectNode, ref permissionsOwner);
            Assert.That(permissionsOwner.IsNull, Is.False);
            Assert.That(permissionsOwner[0].Permissions, Is.Not.EqualTo((uint)PermissionType.None),
                "Owner should have permissions on their own session");

            // 4. Test Context: Other Session (Non-Admin)
            var sessionOtherMock = new Mock<ISession>();
            sessionOtherMock.Setup(s => s.Id).Returns(new NodeId(9999, 1)); // Different sessionId
            sessionOtherMock.Setup(s => s.EffectiveIdentity).Returns(normalRoleIdentity);

            var opContextOther = new OperationContext(
                reqHeader, channelContext, RequestType.Read, RequestLifetime.None, sessionOtherMock.Object);
            var otherContext = new ServerSystemContext(m_serverMock.Object, opContextOther);

            ArrayOf<RolePermissionType> permissionsOther = default;
            sessionObjectNode.OnReadUserRolePermissions(otherContext, sessionObjectNode, ref permissionsOther);
            Assert.That(permissionsOther.IsNull, Is.False);
            Assert.That(permissionsOther[0].Permissions, Is.EqualTo((uint)PermissionType.None),
                "Other non-admin session should NOT have permissions on this session");

            // 5. Any session may browse the server wide subscription array, whose entries are
            // filtered per owning session; only an administrator may read its value.
            NodeState subscriptionArray = manager.FindPredefinedNode<NodeState>(
                VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray);
            ArrayOf<RolePermissionType> permissionsArray = default;
            subscriptionArray.OnReadUserRolePermissions!(otherContext, subscriptionArray, ref permissionsArray);
            Assert.That(permissionsArray[0].Permissions, Is.EqualTo((uint)PermissionType.Browse),
                "Non-admin sessions may browse, but not read, the subscription diagnostics array");

            permissionsArray = default;
            subscriptionArray.OnReadUserRolePermissions(adminContext, subscriptionArray, ref permissionsArray);
            Assert.That(((PermissionType)permissionsArray[0].Permissions).HasFlag(PermissionType.Read), Is.True,
                "Admin should read the subscription diagnostics array");

            foreach (NodeId arrayId in new[]
            {
                VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray,
                VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionSecurityDiagnosticsArray
            })
            {
                NodeState arrayNode = manager.FindPredefinedNode<NodeState>(arrayId);
                permissionsArray = default;
                arrayNode.OnReadUserRolePermissions!(otherContext, arrayNode, ref permissionsArray);
                Assert.That(permissionsArray[0].Permissions, Is.EqualTo((uint)PermissionType.None), arrayId.ToString());
            }
        }

        [Test]
        public async Task DiagnosticsDescendantsAndTransferredSubscriptionsUseOwningSessionAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            static ServiceResult UpdateCallback(ISystemContext ctx, NodeState node, ref Variant value) => ServiceResult.Good;

            NodeId sessionId = await manager.Diagnostics.CreateSessionDiagnosticsAsync(
                manager.SystemContext,
                new SessionDiagnosticsDataType { SessionName = "Owner" },
                UpdateCallback,
                new SessionSecurityDiagnosticsDataType(),
                UpdateCallback).ConfigureAwait(false);

            var subscriptionDiagnostics = new SubscriptionDiagnosticsDataType
            {
                SessionId = sessionId,
                SubscriptionId = 1
            };
            NodeId subscriptionId = await manager.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                manager.SystemContext,
                subscriptionDiagnostics,
                UpdateCallback).ConfigureAwait(false);

            SessionDiagnosticsObjectState sessionNode =
                manager.FindPredefinedNode<SessionDiagnosticsObjectState>(sessionId);
            SubscriptionDiagnosticsState subscriptionNode =
                manager.FindPredefinedNode<SubscriptionDiagnosticsState>(subscriptionId);

            Assert.That(sessionNode, Is.Not.Null);
            Assert.That(subscriptionNode, Is.Not.Null);
            var descendants = new List<BaseInstanceState>();
            sessionNode.GetChildren(manager.SystemContext, descendants);
            Assert.That(descendants, Is.Not.Empty);
            foreach (BaseInstanceState descendant in descendants)
            {
                Assert.That(descendant.OnReadUserRolePermissions, Is.Not.Null);
            }
            Assert.That(subscriptionNode.OnReadUserRolePermissions, Is.Not.Null);

            ServerSystemContext oldOwnerContext = CreateDiagnosticsReadContext(m_serverMock.Object, sessionId);
            ArrayOf<RolePermissionType> permissions = default;
            subscriptionNode.OnReadUserRolePermissions!(
                oldOwnerContext,
                subscriptionNode,
                ref permissions);
            Assert.That(permissions[0].Permissions, Is.Not.EqualTo((uint)PermissionType.None));

            NodeId newSessionId = new(2, 1);
            manager.Diagnostics.RelinkSubscriptionDiagnostics(subscriptionId, sessionId, newSessionId);

            permissions = default;
            subscriptionNode.OnReadUserRolePermissions!(
                oldOwnerContext,
                subscriptionNode,
                ref permissions);
            Assert.That(permissions[0].Permissions, Is.EqualTo((uint)PermissionType.None));

            ServerSystemContext newOwnerContext = CreateDiagnosticsReadContext(m_serverMock.Object, newSessionId);
            permissions = default;
            subscriptionNode.OnReadUserRolePermissions!(
                newOwnerContext,
                subscriptionNode,
                ref permissions);
            Assert.That(permissions[0].Permissions, Is.Not.EqualTo((uint)PermissionType.None));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SessionlessCallerDoesNotOwnOrphanedSubscriptionDiagnosticsAsync(bool restored)
        {
            SetupServerMock();
            var configuration = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), configuration, NullLogger.Instance);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            NodeId owner = restored ? NodeId.Null : new NodeId("former-owner", 1);
            NodeId id = await manager.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                manager.SystemContext,
                new SubscriptionDiagnosticsDataType { SubscriptionId = 123, SessionId = owner },
                static (_, _, ref _) => ServiceResult.Good).ConfigureAwait(false);
            if (!restored)
            {
                manager.Diagnostics.RelinkSubscriptionDiagnostics(id, owner, NodeId.Null);
            }
            SubscriptionDiagnosticsState node = manager.FindPredefinedNode<SubscriptionDiagnosticsState>(id);
            using var operation = new OperationContext(
                new RequestHeader(), null, RequestType.Read, RequestLifetime.None, new UserIdentity());
            var context = new ServerSystemContext(m_serverMock.Object, operation);
            ArrayOf<RolePermissionType> permissions = default;
            node.OnReadUserRolePermissions!(context, node, ref permissions);

            Assert.That(permissions, Is.Not.Empty);
            foreach (RolePermissionType permission in permissions)
            {
                Assert.That(permission.Permissions, Is.EqualTo((uint)PermissionType.None));
            }
            var children = new List<BaseInstanceState>();
            node.GetChildren(manager.SystemContext, children);
            Assert.That(children, Is.Not.Empty);
            foreach (BaseInstanceState child in children)
            {
                child.OnReadUserRolePermissions!(context, child, ref permissions);
                foreach (RolePermissionType permission in permissions)
                {
                    Assert.That(permission.Permissions, Is.EqualTo((uint)PermissionType.None));
                }
            }
        }

        [Test]
        public async Task OnReadDiagnosticsArrayExpectedBehaviorForDifferentTypesAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            var sessionDiag = new SessionDiagnosticsDataType { SessionName = "TestSession", SessionId = new NodeId(1, 1) };
            var sessionSecDiag = new SessionSecurityDiagnosticsDataType { SessionId = new NodeId(1, 1) };
            var subDiag = new SubscriptionDiagnosticsDataType { SubscriptionId = 100, SessionId = new NodeId(1, 1) };

            var sessionDiag2 = new SessionDiagnosticsDataType { SessionName = "TestSession2", SessionId = new NodeId(2, 1) };
            var sessionSecDiag2 = new SessionSecurityDiagnosticsDataType { SessionId = new NodeId(2, 1) };
            var subDiag2 = new SubscriptionDiagnosticsDataType { SubscriptionId = 200, SessionId = new NodeId(2, 1) };

            ServiceResult UpdateCallback(ISystemContext ctx, NodeState node, ref Variant value)
            {
                var instanceState = node as BaseInstanceState;
                if (node.BrowseName.Name == BrowseNames.SessionDiagnostics)
                {
                    value = instanceState?.Parent?.BrowseName.Name == "TestSession" ? Variant.FromStructure(sessionDiag) : Variant.FromStructure(sessionDiag2);
                }
                else if (node.BrowseName.Name == BrowseNames.SessionSecurityDiagnostics)
                {
                    value = instanceState?.Parent?.BrowseName.Name == "TestSession"
                        ? Variant.FromStructure(sessionSecDiag)
                        : Variant.FromStructure(sessionSecDiag2);
                }
                else if (node.BrowseName.Name == "100")
                {
                    value = Variant.FromStructure(subDiag); // Subscription node is named after SubscriptionId
                }
                else if (node.BrowseName.Name == "200")
                {
                    value = Variant.FromStructure(subDiag2);
                }
                else
                {
                    value = Variant.FromStructure(new ServerDiagnosticsSummaryDataType());
                }
                return ServiceResult.Good;
            }

            await manager.Diagnostics.CreateServerDiagnosticsAsync(
                    manager.SystemContext,
                    new ServerDiagnosticsSummaryDataType(),
                    UpdateCallback,
                    CancellationToken.None)
                .ConfigureAwait(false);

            NodeId sessionId = await manager.Diagnostics.CreateSessionDiagnosticsAsync(
                manager.SystemContext,
                sessionDiag,
                UpdateCallback,
                sessionSecDiag,
                UpdateCallback).ConfigureAwait(false);

            subDiag.SessionId = sessionId;

            NodeId subId = await manager.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                manager.SystemContext,
                subDiag,
                UpdateCallback).ConfigureAwait(false);

            subDiag2.SessionId = await manager.Diagnostics.CreateSessionDiagnosticsAsync(
                manager.SystemContext,
                sessionDiag2,
                UpdateCallback,
                sessionSecDiag2,
                UpdateCallback).ConfigureAwait(false);

            NodeId subId2 = await manager.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                manager.SystemContext,
                subDiag2,
                UpdateCallback).ConfigureAwait(false);

            manager.Diagnostics.ForceDiagnosticsScan();

            var adminIdentity = new UserIdentity("admin", []);
            var namespaces = new NamespaceTable();
            namespaces.Append(Ua.Namespaces.OpcUa);
            var roleIdentity = new RoleBasedIdentity(adminIdentity, [Role.SecurityAdmin], namespaces);
            var sessionMock = new Mock<ISession>();
            sessionMock.Setup(s => s.Id).Returns(new NodeId(9999, 1));
            sessionMock.Setup(s => s.EffectiveIdentity).Returns(roleIdentity);
            var endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.SignAndEncrypt };
            var secureChannelContext = new SecureChannelContext(
                "1",
                endpoint,
                RequestEncoding.Binary,
                clientChannelCertificate: null,
                serverChannelCertificate: null,
                channelThumbprint: null);
            var opContext = new OperationContext(
                new RequestHeader(),
                secureChannelContext,
                RequestType.Read,
                RequestLifetime.None,
                sessionMock.Object);
            var adminContext = new ServerSystemContext(m_serverMock.Object, opContext);

            SessionDiagnosticsArrayState sessionArrayNode = manager.FindPredefinedNode<SessionDiagnosticsArrayState>(
VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionDiagnosticsArray);
            (ServiceResult result, Variant arrayValue) = await sessionArrayNode.InvokeValueReadAsync(adminContext)
                .ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(arrayValue.TryGetValue(out ArrayOf<ExtensionObject> sessionArray), Is.True);
            Assert.That(sessionArray.Count, Is.EqualTo(2));
            sessionArray[0].TryGetValue(out SessionDiagnosticsDataType? sessionDiagObj);
            Assert.That(sessionDiagObj!.SessionName, Is.EqualTo("TestSession"));

            SessionSecurityDiagnosticsArrayState sessionSecurityArrayNode = manager.FindPredefinedNode<SessionSecurityDiagnosticsArrayState>(
VariableIds.Server_ServerDiagnostics_SessionsDiagnosticsSummary_SessionSecurityDiagnosticsArray);
            arrayValue = default;
            (result, arrayValue) = await sessionSecurityArrayNode.InvokeValueReadAsync(adminContext).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(arrayValue.TryGetValue(out ArrayOf<ExtensionObject> sessionSecurityArray), Is.True);
            Assert.That(sessionSecurityArray.Count, Is.EqualTo(2));
            sessionSecurityArray[0].TryGetValue(out SessionSecurityDiagnosticsDataType? sessionSecDiagObj);
            Assert.That(sessionSecDiagObj!.SessionId, Is.EqualTo(sessionId));

            SubscriptionDiagnosticsArrayState subArrayNode = manager.FindPredefinedNode<SubscriptionDiagnosticsArrayState>(
VariableIds.Server_ServerDiagnostics_SubscriptionDiagnosticsArray);

            arrayValue = default;
            (result, arrayValue) = await subArrayNode.InvokeValueReadAsync(adminContext).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(arrayValue.TryGetValue(out ArrayOf<ExtensionObject> subArray), Is.True);
            Assert.That(subArray.Count, Is.EqualTo(2));
            subArray[0].TryGetValue(out SubscriptionDiagnosticsDataType? subDiagObj);
            Assert.That(subDiagObj!.SubscriptionId, Is.EqualTo(100));

            // Test unauthorized non-admin user accessing their own session
            var normalIdentity = new UserIdentity("user", []);
            var normalRoleIdentity = new RoleBasedIdentity(normalIdentity, [Role.AuthenticatedUser], namespaces);
            var normalSessionMock = new Mock<ISession>();
            normalSessionMock.Setup(s => s.Id).Returns(sessionId); // set to first session
            normalSessionMock.Setup(s => s.EffectiveIdentity).Returns(normalRoleIdentity);
            var normalOpContext = new OperationContext(
                new RequestHeader(),
                secureChannelContext,
                RequestType.Read,
                RequestLifetime.None,
                normalSessionMock.Object);
            var normalContext = new ServerSystemContext(m_serverMock.Object, normalOpContext);

            manager.Diagnostics.ForceDiagnosticsScan();

            arrayValue = default;
            (result, arrayValue) = await sessionArrayNode.InvokeValueReadAsync(normalContext).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(arrayValue.TryGetValue(out ArrayOf<ExtensionObject> normalSessionArray), Is.True);
            Assert.That(normalSessionArray.Count, Is.EqualTo(1));
            normalSessionArray[0].TryGetValue(out SessionDiagnosticsDataType? normalSessionDiagObj);
            Assert.That(normalSessionDiagObj!.SessionName, Is.EqualTo("TestSession"));

            manager.Diagnostics.ForceDiagnosticsScan();

            arrayValue = default;
            (result, arrayValue) = await sessionSecurityArrayNode.InvokeValueReadAsync(normalContext).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(arrayValue.TryGetValue(out ArrayOf<ExtensionObject> normalSessionSecArray), Is.True);
            Assert.That(normalSessionSecArray.Count, Is.EqualTo(1));
            normalSessionSecArray[0].TryGetValue(out SessionSecurityDiagnosticsDataType? normalSessionSecDiagObj);
            Assert.That(normalSessionSecDiagObj!.SessionId, Is.EqualTo(sessionId));

            manager.Diagnostics.ForceDiagnosticsScan();

            arrayValue = default;
            (result, arrayValue) = await subArrayNode.InvokeValueReadAsync(normalContext).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(arrayValue.TryGetValue(out ArrayOf<ExtensionObject> normalSubArray), Is.True);
            Assert.That(normalSubArray.Count, Is.EqualTo(1));
            normalSubArray[0].TryGetValue(out SubscriptionDiagnosticsDataType? normalSubDiagObj);
            Assert.That(normalSubDiagObj!.SessionId, Is.EqualTo(sessionId));

            // Test if recently scanned just returns Good
            (result, arrayValue) = await sessionArrayNode.InvokeValueReadAsync(adminContext).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));

            // Test behavior when diagnostics are disabled
            await manager.Diagnostics.SetDiagnosticsEnabledAsync(manager.SystemContext, false).ConfigureAwait(false);
            (result, arrayValue) = await sessionArrayNode.InvokeValueReadAsync(adminContext).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));
        }

        [Test]
        public async Task MonitoredItemLifecycleChangesDiagnosticsMonitoringAndSamplingAsync()
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();

            // Required for CreateMonitoredItemsAsync
            using var queueFactory = new MonitoredItemQueueFactory(m_serverMock.Object.Telemetry);
            m_serverMock.Setup(s => s.MonitoredItemQueueFactory)
                .Returns(queueFactory);

            using var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            var externalRefs = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(externalRefs).ConfigureAwait(false);

            var endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.SignAndEncrypt };
            var secureChannelContext = new SecureChannelContext(
                "1",
                endpoint,
                RequestEncoding.Binary,
                clientChannelCertificate: null,
                serverChannelCertificate: null,
                channelThumbprint: null);

            var mockIdentity = new UserIdentity("admin", []);
            var mockRoleIdentity = new RoleBasedIdentity(mockIdentity, [Role.SecurityAdmin], m_serverMock.Object.NamespaceUris);

            // the monitored item samples for a session the server runs.
            using Opc.Ua.Server.Session session = TestSessions.Create(
                m_serverMock.Object,
                mockIdentity,
                mockRoleIdentity,
                new NodeId(1, 1),
                endpoint,
                secureChannelId: "1");

            var opContext = new OperationContext(new RequestHeader(), secureChannelContext, RequestType.Read, RequestLifetime.None, session);
            var sysContext = new ServerSystemContext(m_serverMock.Object, opContext);

            static ServiceResult UpdateCallback(ISystemContext ctx, NodeState node, ref Variant value)
            {
                value = Variant.FromStructure(new ServerDiagnosticsSummaryDataType { CurrentSessionCount = 42 });
                return ServiceResult.Good;
            }

            await manager.Diagnostics.CreateServerDiagnosticsAsync(
                manager.SystemContext,
                new ServerDiagnosticsSummaryDataType(),
                UpdateCallback,
                CancellationToken.None).ConfigureAwait(false);

            ServerDiagnosticsSummaryState summaryNode =
                manager.FindPredefinedNode<ServerDiagnosticsSummaryState>(VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary);
            Assert.That(summaryNode, Is.Not.Null);

            var itemToCreate = new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = summaryNode.NodeId, AttributeId = Attributes.Value },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 1, SamplingInterval = 10, QueueSize = 10 }
            };

            var itemsToCreate = new List<MonitoredItemCreateRequest> { itemToCreate };
            var createErrors = new List<ServiceResult> { null! };
            var filterErrors = new List<MonitoringFilterResult> { null! };
            var monitoredItems = new List<IMonitoredItem> { null! };

            await manager.CreateMonitoredItemsAsync(
                opContext,
                1,
                100,
TimestampsToReturn.Both,
                itemsToCreate,
                createErrors,
                filterErrors,
                monitoredItems,
                false,
                new MonitoredItemIdFactory()).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(createErrors[0]), Is.True);
            var monitoredItem = monitoredItems[0] as IDataChangeMonitoredItem;
            Assert.That(monitoredItem, Is.Not.Null);

            // Push an update
            manager.Diagnostics.ForceDiagnosticsScan();

            // Wait for internal timer to call DoSample
            bool valueQueued = false;
            for (int i = 0; i < 10; i++)
            {
                var notifications = new Queue<MonitoredItemNotification>();
                var diagnostics = new Queue<DiagnosticInfo>();
                monitoredItem.Publish(
                    opContext,
                    notifications,
                    diagnostics,
                    1,
                    NullLogger.Instance);

                if (notifications.Count > 0)
                {
                    valueQueued = true;
                    break;
                }

                await Task.Delay(250).ConfigureAwait(false);
            }

            Assert.That(valueQueued, Is.True, "MonitoredItem did not receive updated value from sampling timer.");

            // Delete nodes
            var processedItems = new List<bool> { false };
            var deleteErrors = new List<ServiceResult> { null! };

            await manager.DeleteMonitoredItemsAsync(
                opContext,
                [monitoredItem!],
                processedItems,
                deleteErrors).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(deleteErrors[0]), Is.True);
        }

        [Test]
        public async Task RequestServerStateChangeAcceptsRunningAndClearsEstimatedReturnTimeAsync()
        {
            (ServerNodeManager manager, RequestServerStateChangeMethodState method) =
                await CreateRequestServerStateChangeManagerAsync(ServerState.Running).ConfigureAwait(false);
            using (manager)
            {
                ServerObjectState serverObject = manager.FindPredefinedNode<ServerObjectState>(ObjectIds.Server);
                serverObject.EstimatedReturnTime!.Value = new DateTimeUtc(2030, 1, 1);

                ServiceResult result = await CallRequestServerStateChangeAsync(
                    method, CreateAdminContext(m_serverMock.Object, Role.SecurityAdmin),
                    ServerState.Running, restart: false).ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(serverObject.EstimatedReturnTime.Value, Is.EqualTo(DateTimeUtc.MinValue));
            }
        }

        [Test]
        public async Task RequestServerStateChangeAcceptsNoConfigurationAndPublishesEstimatedReturnTimeAsync()
        {
            (ServerNodeManager manager, RequestServerStateChangeMethodState method) =
                await CreateRequestServerStateChangeManagerAsync(ServerState.NoConfiguration).ConfigureAwait(false);
            using (manager)
            {
                ServerObjectState serverObject = manager.FindPredefinedNode<ServerObjectState>(ObjectIds.Server);
                serverObject.EstimatedReturnTime!.Value = new DateTimeUtc(2030, 1, 1);
                var estimatedReturnTime = new DateTimeUtc(2031, 2, 3);

                ServiceResult result = await CallRequestServerStateChangeAsync(
                    method, CreateAdminContext(m_serverMock.Object, Role.SecurityAdmin),
                    ServerState.NoConfiguration, restart: false, estimatedReturnTime).ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(serverObject.EstimatedReturnTime.Value, Is.EqualTo(estimatedReturnTime));
            }
        }

        [Test]
        public async Task RequestServerStateChangeRejectsStatesThatWouldHaltTheServerAsync(
            [Values(
                ServerState.Suspended,
                ServerState.Test,
                ServerState.Failed,
                ServerState.Shutdown,
                ServerState.CommunicationFault,
                ServerState.NoConfiguration,
                ServerState.Unknown)] ServerState state)
        {
            (ServerNodeManager manager, RequestServerStateChangeMethodState method) =
                await CreateRequestServerStateChangeManagerAsync(ServerState.Running).ConfigureAwait(false);
            using (manager)
            {
                ServiceResult result = await CallRequestServerStateChangeAsync(
                    method, CreateAdminContext(m_serverMock.Object, Role.SecurityAdmin),
                    state, restart: false).ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                m_serverMock.Verify(s => s.UpdateServerStatus(It.IsAny<System.Action<ServerStatusValue>>()), Times.Never);
            }
        }

        [Test]
        public async Task RequestServerStateChangeRejectsRestartAsync()
        {
            (ServerNodeManager manager, RequestServerStateChangeMethodState method) =
                await CreateRequestServerStateChangeManagerAsync(ServerState.Running).ConfigureAwait(false);
            using (manager)
            {
                ServiceResult result = await CallRequestServerStateChangeAsync(
                    method, CreateAdminContext(m_serverMock.Object, Role.SecurityAdmin),
                    ServerState.Running, restart: true).ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            }
        }

        [Test]
        public async Task RequestServerStateChangeRequiresSecurityAdminAsync()
        {
            (ServerNodeManager manager, RequestServerStateChangeMethodState method) =
                await CreateRequestServerStateChangeManagerAsync(ServerState.Running).ConfigureAwait(false);
            using (manager)
            {
                ServiceResult result = await CallRequestServerStateChangeAsync(
                    method, CreateAdminContext(m_serverMock.Object, Role.ConfigureAdmin),
                    ServerState.Running, restart: false).ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }
        }

        private async Task<(ServerNodeManager, RequestServerStateChangeMethodState)>
            CreateRequestServerStateChangeManagerAsync(ServerState currentState)
        {
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            SetupServerMock();
            m_serverMock.Setup(s => s.CurrentState).Returns(currentState);

            var manager = new ServerNodeManager(m_serverMock.Object.AsNodeProviderContext(), config, NullLogger.Instance);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            ServerObjectState serverObject = manager.FindPredefinedNode<ServerObjectState>(ObjectIds.Server);
            m_serverMock.Setup(s => s.ServerObject).Returns(serverObject);

            RequestServerStateChangeMethodState method =
                manager.FindPredefinedNode<RequestServerStateChangeMethodState>(
                    MethodIds.Server_RequestServerStateChange);
            Assert.That(method, Is.Not.Null, "RequestServerStateChange should exist.");
            Assert.That(method.OnCall, Is.Not.Null, "RequestServerStateChange OnCall should be wired.");
            return (manager, method);
        }

        private static ValueTask<ServiceResult> CallRequestServerStateChangeAsync(
            RequestServerStateChangeMethodState method,
            ISystemContext context,
            ServerState state,
            bool restart,
            DateTimeUtc estimatedReturnTime = default)
        {
            ArrayOf<Variant> inputs =
            [
                Variant.From((int)state),
                Variant.From(estimatedReturnTime),
                Variant.From(0u),
                Variant.From(new LocalizedText("en-US", "test")),
                Variant.From(restart)
            ];
            return method.InvokeOnCallAsync(context, ObjectIds.Server, inputs, []);
        }

        private static ServerSystemContext CreateAdminContext(IServerInternal server, Role role)
        {
            var namespaces = new NamespaceTable();
            namespaces.Append(Ua.Namespaces.OpcUa);
            var identity = new RoleBasedIdentity(
                new UserIdentity("admin", []),
                [Role.AuthenticatedUser, role],
                namespaces);
            var session = new Mock<ISession>();
            session.Setup(value => value.Id).Returns(new NodeId(1, 1));
            session.Setup(value => value.EffectiveIdentity).Returns(identity);
            var channelContext = new SecureChannelContext(
                "1",
                new EndpointDescription { SecurityMode = MessageSecurityMode.SignAndEncrypt },
                RequestEncoding.Binary,
                clientChannelCertificate: null,
                serverChannelCertificate: null,
                channelThumbprint: null);
            var operationContext = new OperationContext(
                new RequestHeader(),
                channelContext,
                RequestType.Call,
                RequestLifetime.None,
                session.Object);
            return new ServerSystemContext(server, operationContext);
        }

        private static ServerSystemContext CreateDiagnosticsReadContext(
            IServerInternal server,
            NodeId sessionId)
        {
            var namespaces = new NamespaceTable();
            namespaces.Append(Ua.Namespaces.OpcUa);
            var identity = new RoleBasedIdentity(
                new UserIdentity("owner", []),
                [Role.AuthenticatedUser],
                namespaces);
            var session = new Mock<ISession>();
            session.Setup(value => value.Id).Returns(sessionId);
            session.Setup(value => value.EffectiveIdentity).Returns(identity);
            var endpoint = new EndpointDescription
            {
                SecurityMode = MessageSecurityMode.SignAndEncrypt
            };
            var channelContext = new SecureChannelContext(
                "1",
                endpoint,
                RequestEncoding.Binary,
                clientChannelCertificate: null,
                serverChannelCertificate: null,
                channelThumbprint: null);
            var operationContext = new OperationContext(
                new RequestHeader(),
                channelContext,
                RequestType.Read,
                RequestLifetime.None,
                session.Object);
            return new ServerSystemContext(server, operationContext);
        }
    }
}
