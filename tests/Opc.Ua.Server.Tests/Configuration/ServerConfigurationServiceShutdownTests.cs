// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests that <see cref="ServerConfigurationService"/> (hosted by the
    /// <see cref="ServerNodeManager"/>) deterministically
    /// drains or cancels the deferred post-<c>ApplyChanges</c> work
    /// (OPC 10000-12 §7.10.9) during server shutdown / disposal so it never
    /// runs against listeners or managers that are about to be torn down.
    /// </summary>
    [TestFixture]
    [Category("ServerConfigurationService")]
    [NonParallelizable]
    [Parallelizable(ParallelScope.None)]
    public class ServerConfigurationServiceShutdownTests
    {
        private static readonly ITelemetryContext s_telemetry = NUnitTelemetryContext.Create();

        private ServerFixture<StandardServer> m_fixture = null!;
        private StandardServer m_server = null!;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_fixture = new ServerFixture<StandardServer>(t => new ReferenceServer(t));
            m_server = await m_fixture.StartAsync().ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_fixture != null)
            {
                await m_fixture.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task DeleteAddressSpaceAsyncCancelsDeferredApplyGracePeriodAsync()
        {
            // A long grace period is configured so that, if shutdown failed to
            // cancel it, DeleteAddressSpaceAsync would block for the full grace.
            // The isolated manager shares the running server's serverInternal
            // but owns its own (empty) address space, so tearing it down does
            // not disturb the shared fixture server.
            IServerInternal serverInternal = m_server.CurrentInstance;
            var coordinator = new PushConfigurationTransactionCoordinator(serverInternal.Telemetry);
            using var manager = new ServerNodeManager(
                serverInternal.AsNodeProviderContext(),
                m_fixture.Config,
                serverInternal.Telemetry.CreateLogger<ServerConfigurationService>(),
                timeProvider: null,
                aliasNameOptions: null,
                pushConfiguration: new PushConfigurationDependencies { Coordinator = coordinator });
            ServerConfigurationService serverConfiguration = manager.ServerConfiguration!;
            serverConfiguration.ApplyChangesGracePeriod = TimeSpan.FromSeconds(30);

            var sessionId = new NodeId(Guid.NewGuid(), 1);
            var certificateType = new NodeId(Guid.NewGuid(), 1);
            using Certificate rotated = CertificateBuilder
                .Create("CN=ShutdownGrace " + Guid.NewGuid().ToString("N")[..8])
                .SetRSAKeySize(2048)
                .CreateForRSA();

            coordinator.Stage(sessionId, new PushConfigurationOperation
            {
                AffectedCertificateType = certificateType,
                CommitAsync = _ =>
                {
                    InvokeRegisterPendingRotation(serverConfiguration, certificateType, rotated);
                    return Task.CompletedTask;
                }
            });

            ServiceResult result = await InvokeApplyChangesAsync(serverConfiguration, sessionId).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(result), Is.True);

            var stopwatch = Stopwatch.StartNew();
            await manager.DeleteAddressSpaceAsync(CancellationToken.None).ConfigureAwait(false);
            stopwatch.Stop();

            Assert.That(
                stopwatch.Elapsed,
                Is.LessThan(TimeSpan.FromSeconds(10)),
                "shutdown must cancel the 30s grace period rather than waiting it out");

            // The manager's `using` scope disposes it at method end; the
            // deferred task is already drained (asserted below), so CA2025's
            // "a task may use a disposed instance" cannot actually occur here.
#pragma warning disable CA2025
            Task pending = GetPendingApplyChangesTask(serverConfiguration);
#pragma warning restore CA2025
            Assert.That(pending.IsCompleted, Is.True, "the deferred apply must be drained after DeleteAddressSpaceAsync");
        }

        /// <summary>
        /// A cut is left to an apply that is still blocked in its commit when the shutdown
        /// begins, before or after the cut is left to it. The shutdown waits for neither the
        /// apply nor the cut, and pending drains complete.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ShutdownCompletesCutsLeftToARunningApplyAsync(bool signalledBeforeTheCutIsLeft)
        {
            var serverInternal = (ServerInternalData)m_server.CurrentInstance;
            var coordinator = new PushConfigurationTransactionCoordinator(serverInternal.Telemetry);
            using var manager = new ServerNodeManager(
                serverInternal.AsNodeProviderContext(),
                m_fixture.Config,
                serverInternal.Telemetry.CreateLogger<ServerConfigurationService>(),
                timeProvider: null,
                aliasNameOptions: null,
                pushConfiguration: new PushConfigurationDependencies { Coordinator = coordinator });
            ServerConfigurationService serverConfiguration = manager.ServerConfiguration!;
            serverConfiguration.ApplyChangesGracePeriod = TimeSpan.Zero;
            var certificateType = new NodeId(Guid.NewGuid(), 1);
            using Certificate rotated = CertificateBuilder.Create("CN=ShutdownDeferredCut").CreateForRSA();

            var cutting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCut = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var committing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCommit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var listener = new Mock<ITransportListener>();
            listener.As<ITransportListenerCertificateRotation>()
                .Setup(l => l.CloseChannelsForCertificateAsync(
                    It.IsAny<Certificate>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    cutting.TrySetResult(true);
                    await releaseCut.Task.ConfigureAwait(false);
                    return [];
                });
            IReadOnlyList<ITransportListener> originalListeners = serverInternal.TransportListeners;
            serverInternal.SetTransportListenerRegistry([listener.Object]);
            Task<ServiceResult> blocked = Task.FromResult(ServiceResult.Good);
            var limit = TimeSpan.FromSeconds(30);
            try
            {
                var first = new NodeId(Guid.NewGuid(), 1);
                coordinator.Stage(first, new PushConfigurationOperation
                {
                    AffectedCertificateType = certificateType,
                    CommitAsync = _ =>
                    {
                        InvokeRegisterPendingRotation(serverConfiguration, certificateType, rotated);
                        return Task.CompletedTask;
                    }
                });
                ServiceResult result = await InvokeApplyChangesAsync(serverConfiguration, first).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(result), Is.True);
                Task drain = serverConfiguration.DrainPendingApplyChangesAsync();
                await cutting.Task.WaitAsync(limit).ConfigureAwait(false);

                var second = new NodeId(Guid.NewGuid(), 1);
                coordinator.Stage(second, new PushConfigurationOperation
                {
                    CommitAsync = async _ =>
                    {
                        committing.TrySetResult(true);
                        await releaseCommit.Task.ConfigureAwait(false);
                    }
                });
                blocked = InvokeApplyChangesAsync(serverConfiguration, second);
                await committing.Task.WaitAsync(limit).ConfigureAwait(false);

                if (signalledBeforeTheCutIsLeft)
                {
                    serverConfiguration.PushConfiguration.CancelPendingWork();
                    releaseCut.TrySetResult(true);
                }
                else
                {
                    releaseCut.TrySetResult(true);
                    await GetPendingApplyChangesTask(serverConfiguration).WaitAsync(limit).ConfigureAwait(false);
                    Assert.That(drain.IsCompleted, Is.False, "The cut was left to the running apply.");
                }

                await serverConfiguration.PushConfiguration.PrepareForShutdownAsync().AsTask()
                    .WaitAsync(limit).ConfigureAwait(false);
                await drain.WaitAsync(limit).ConfigureAwait(false);
                Assert.That(blocked.IsCompleted, Is.False);
            }
            finally
            {
                releaseCut.TrySetResult(true);
                releaseCommit.TrySetResult(true);
                await blocked.WaitAsync(limit).ConfigureAwait(false);
                serverInternal.SetTransportListenerRegistry(originalListeners);
            }
            await serverConfiguration.DrainPendingApplyChangesAsync().WaitAsync(limit).ConfigureAwait(false);
        }

        /// <summary>
        /// The push surface is disposed after a failing apply reserved an empty successor, but
        /// before that is accepted as background work. It still completes, after the cut that
        /// runs in the earlier apply and that is left to it.
        /// </summary>
        [Test]
        public async Task ApplyRejectedByTheDisposedBackgroundScopeCompletesAsync()
        {
            var serverInternal = (ServerInternalData)m_server.CurrentInstance;
            var coordinator = new PushConfigurationTransactionCoordinator(serverInternal.Telemetry);
            using var manager = new ServerNodeManager(
                serverInternal.AsNodeProviderContext(),
                m_fixture.Config,
                serverInternal.Telemetry.CreateLogger<ServerConfigurationService>(),
                timeProvider: null,
                aliasNameOptions: null,
                pushConfiguration: new PushConfigurationDependencies { Coordinator = coordinator });
            ServerConfigurationService serverConfiguration = manager.ServerConfiguration!;
            serverConfiguration.ApplyChangesGracePeriod = TimeSpan.Zero;
            var certificateType = new NodeId(Guid.NewGuid(), 1);
            using Certificate rotated = CertificateBuilder.Create("CN=ShutdownRejectedApply").CreateForRSA();

            var cutting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCut = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var listener = new Mock<ITransportListener>();
            listener.As<ITransportListenerCertificateRotation>()
                .Setup(l => l.CloseChannelsForCertificateAsync(
                    It.IsAny<Certificate>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    cutting.TrySetResult(true);
                    await releaseCut.Task.ConfigureAwait(false);
                    return [];
                });
            IReadOnlyList<ITransportListener> originalListeners = serverInternal.TransportListeners;
            serverInternal.SetTransportListenerRegistry([listener.Object]);
            var limit = TimeSpan.FromSeconds(30);
            try
            {
                var first = new NodeId(Guid.NewGuid(), 1);
                coordinator.Stage(first, new PushConfigurationOperation
                {
                    AffectedCertificateType = certificateType,
                    CommitAsync = _ =>
                    {
                        InvokeRegisterPendingRotation(serverConfiguration, certificateType, rotated);
                        return Task.CompletedTask;
                    }
                });
                ServiceResult result = await InvokeApplyChangesAsync(serverConfiguration, first).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(result), Is.True);
                Task firstDrain = serverConfiguration.DrainPendingApplyChangesAsync();
                await cutting.Task.WaitAsync(limit).ConfigureAwait(false);

                // Signal shutdown without draining the cut, which this test still holds.
                ((BackgroundTaskScope)typeof(ServerPushConfiguration)
                    .GetField("m_backgroundWork", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(serverConfiguration.PushConfiguration)!).Dispose();
                var second = new NodeId(Guid.NewGuid(), 1);
                coordinator.Stage(second, new PushConfigurationOperation
                {
                    CommitAsync = _ => throw new ServiceResultException(StatusCodes.BadCertificateInvalid)
                });
                result = await InvokeApplyChangesAsync(serverConfiguration, second).ConfigureAwait(false);
                Assert.That(ServiceResult.IsBad(result), Is.True);
                Task secondDrain = serverConfiguration.DrainPendingApplyChangesAsync();
                Assert.That(secondDrain.IsCompleted, Is.False, "The earlier cut is still running.");

                releaseCut.TrySetResult(true);
                await GetPendingApplyChangesTask(serverConfiguration).WaitAsync(limit).ConfigureAwait(false);
                await secondDrain.WaitAsync(limit).ConfigureAwait(false);
                await firstDrain.WaitAsync(limit).ConfigureAwait(false);
            }
            finally
            {
                releaseCut.TrySetResult(true);
                serverInternal.SetTransportListenerRegistry(originalListeners);
            }
        }

        [Test]
        public async Task DisposeSignalsCancellationOfPendingDeferredApplyAsync()
        {
            // Dispose must never block on async work, but it still signals the
            // pending deferred apply to stop (covering the direct-construction
            // path where DeleteAddressSpaceAsync is not invoked). The task then
            // completes without waiting the full grace period.
            IServerInternal serverInternal = m_server.CurrentInstance;
            var coordinator = new PushConfigurationTransactionCoordinator(serverInternal.Telemetry);
            var manager = new ServerNodeManager(
                serverInternal.AsNodeProviderContext(),
                m_fixture.Config,
                serverInternal.Telemetry.CreateLogger<ServerConfigurationService>(),
                timeProvider: null,
                aliasNameOptions: null,
                pushConfiguration: new PushConfigurationDependencies { Coordinator = coordinator });
            ServerConfigurationService serverConfiguration = manager.ServerConfiguration!;
            serverConfiguration.ApplyChangesGracePeriod = TimeSpan.FromSeconds(30);

            var sessionId = new NodeId(Guid.NewGuid(), 1);
            var certificateType = new NodeId(Guid.NewGuid(), 1);
            using Certificate rotated = CertificateBuilder
                .Create("CN=ShutdownDispose " + Guid.NewGuid().ToString("N")[..8])
                .SetRSAKeySize(2048)
                .CreateForRSA();

            coordinator.Stage(sessionId, new PushConfigurationOperation
            {
                AffectedCertificateType = certificateType,
                CommitAsync = _ =>
                {
                    InvokeRegisterPendingRotation(serverConfiguration, certificateType, rotated);
                    return Task.CompletedTask;
                }
            });

            Task pending;
            try
            {
                ServiceResult result = await InvokeApplyChangesAsync(serverConfiguration, sessionId).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(result), Is.True);
                // Dispose (below) intentionally races the still-in-flight
                // deferred apply: this test verifies Dispose only signals
                // cancellation and never blocks, with the task completing
                // afterwards. CA2025 (a task may use a disposed manager) is
                // therefore expected and intentional here.
#pragma warning disable CA2025
                pending = GetPendingApplyChangesTask(serverConfiguration);
#pragma warning restore CA2025
                Assert.That(pending.IsCompleted, Is.False, "the deferred apply is still in its grace period");
            }
            finally
            {
                manager.Dispose();
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await pending.WaitAsync(timeout.Token).ConfigureAwait(false);
            Assert.That(pending.IsCompleted, Is.True);
        }

        [Test]
        public async Task DeleteAddressSpaceAsyncDrainsInProgressDeferredEffectsAsync()
        {
            // A blocking §7.10.9 effect handler simulates deferred effects that
            // are already running when shutdown begins. DeleteAddressSpaceAsync
            // must wait for them to finish (drain) rather than returning while
            // they still run against a manager/server being torn down. Uses a
            // dedicated server that this test alone tears down.
            var fixture = new ServerFixture<StandardServer>(t => new ReferenceServer(t));
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                IServerInternal serverInternal = server.CurrentInstance;
                var serverNodeManager = (ServerNodeManager)serverInternal.ServerNodeManager;
                ServerConfigurationService configService = serverNodeManager.ServerConfiguration!;
                NodeState? node = await serverInternal.NodeManager
                    .FindNodeInAddressSpaceAsync(ObjectIds.ServerConfiguration)
                    .ConfigureAwait(false);
                var configNode = (ServerConfigurationState)node!;

                var handler = new BlockingEffectHandler();
                ReplaceEffectHandler(configService, handler);
                configService.ApplyChangesGracePeriod = TimeSpan.Zero;

                var sessionId = new NodeId(Guid.NewGuid(), 1);
                IPushConfigurationTransactionCoordinator coordinator = GetCoordinator(configService);
                coordinator.Stage(sessionId, new PushConfigurationOperation
                {
                    AffectedTrustList =
                        ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup_TrustList,
                    CommitAsync = _ => Task.CompletedTask
                });

                ServiceResult applyResult = await configNode.ApplyChanges!.InvokeOnCallAsync(
                    CreateAdminContextForSession(sessionId),
                    configNode.NodeId,
                    ArrayOf<Variant>.Empty,
                    new List<Variant>()).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(applyResult), Is.True);

                using (var enteredTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    await handler.Entered.WaitAsync(enteredTimeout.Token).ConfigureAwait(false);
                }

                Task delete = serverNodeManager.DeleteAddressSpaceAsync(CancellationToken.None).AsTask();
                Assert.That(
                    delete.IsCompleted,
                    Is.False,
                    "shutdown must wait for the in-progress deferred effect to drain");

                handler.Release();

                using (var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    await delete.WaitAsync(drainTimeout.Token).ConfigureAwait(false);
                }

                Assert.That(handler.InvocationCount, Is.EqualTo(1));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private static async Task<ServiceResult> InvokeApplyChangesAsync(
            ServerConfigurationService manager,
            NodeId sessionId)
        {
            return await manager.PushConfiguration.ApplyChanges.ApplyChangesAsync(
                CreateAdminContextForSession(sessionId),
                null!,
                NodeId.Null,
                CancellationToken.None).ConfigureAwait(false);
        }

        private static void InvokeRegisterPendingRotation(
            ServerConfigurationService manager,
            NodeId certificateType,
            Certificate oldCertificateWithKey)
        {
            manager.CertificatePush.RegisterPendingRotation(certificateType, oldCertificateWithKey);
        }

        private static Task GetPendingApplyChangesTask(ServerConfigurationService manager)
        {
            return manager.PushConfiguration.ApplyChanges.PendingApplyChangesTask;
        }

        private static IPushConfigurationTransactionCoordinator GetCoordinator(ServerConfigurationService manager)
        {
            return manager.PushConfiguration.Coordinator;
        }

        private static void ReplaceEffectHandler(
            ServerConfigurationService manager,
            IPushConfigurationTrustListEffectHandler handler)
        {
            manager.PushConfiguration.TrustMaterial.EffectHandler = handler;
        }

        private static SessionSystemContext CreateAdminContextForSession(NodeId sessionId)
        {
            var identity = new Mock<IUserIdentity>();
            identity.Setup(i => i.TokenType).Returns(UserTokenType.UserName);
            identity.Setup(i => i.DisplayName).Returns(nameof(UserTokenType.UserName));
            identity.Setup(i => i.GrantedRoleIds)
                .Returns(ArrayOf.Wrapped(ObjectIds.WellKnownRole_SecurityAdmin));

            var session = new Mock<ISession>();
            session.Setup(s => s.Id).Returns(sessionId);
            session.Setup(s => s.EffectiveIdentity).Returns(identity.Object);
            session.Setup(s => s.PreferredLocales).Returns([]);

            var endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.SignAndEncrypt };
            var channelContext = new SecureChannelContext("test", endpoint, RequestEncoding.Binary);
            var operationContext = new OperationContext(
                new RequestHeader(),
                channelContext,
                RequestType.Call,
                RequestLifetime.None,
                session.Object);
            return new SessionSystemContext(operationContext, s_telemetry)
            {
                NamespaceUris = new NamespaceTable(),
                ServerUris = new StringTable()
            };
        }

        private sealed class BlockingEffectHandler : IPushConfigurationTrustListEffectHandler
        {
            private readonly TaskCompletionSource<bool> m_entered =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> m_release =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Entered => m_entered.Task;

            public int InvocationCount { get; private set; }

            public void Release()
            {
                m_release.TrySetResult(true);
            }

            public async ValueTask ApplyAsync(
                PushConfigurationTrustListEffectContext context,
                CancellationToken cancellationToken = default)
            {
                InvocationCount++;
                m_entered.TrySetResult(true);
                await m_release.Task.ConfigureAwait(false);
            }
        }
    }
}
