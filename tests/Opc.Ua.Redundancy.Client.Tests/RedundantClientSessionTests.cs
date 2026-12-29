// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: system-under-test disposables are created per test and released at teardown;
//   there is no cross-test resource leak. Suppressed file-level for the suite.
#pragma warning disable CA2000 // Dispose objects before losing scope

// CA2007: tests run without a SynchronizationContext; ConfigureAwait(false)
// adds noise without a behavioural benefit. Disabled file-level for the suite.
#pragma warning disable CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.FileSystem;
using Opc.Ua.Redundancy;
using Opc.Ua.Redundancy.Client;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Redundancy.Tests
{
    /// <summary>
    /// Unit tests for the transparent redundant client session facade.
    /// </summary>
    [TestFixture]
    [Category("ClientRedundancy")]
    public sealed class RedundantClientSessionTests
    {
        private ITelemetryContext m_telemetry = null!;

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
        }

        /// <summary>
        /// Typed output support follows the current leader rather than the session active when the proxy was created.
        /// </summary>
        [Test]
        public async Task TypedProxyGuardFollowsTheActiveLeaderAsync()
        {
            var leader = new Mock<ISession>();
            leader.As<IApplicationValueDelivery>().SetupGet(s => s.TypedOutputSession).Returns((ISessionClient?)null);
            ISession current = leader.Object;
            using var store = new InMemorySharedKeyValueStore();
            var coordinator = new ClientReplicaCoordinator(
                new ClientReplicaOptions { CreateSessionAsync = _ => default },
                new StaticLeaderElection(true), store, NullRecordProtector.Instance, m_telemetry);
            await using var facade = new RedundantClientSession(coordinator, () => current);
            Assert.That(() => ObjectTypeClient.RequireTypedOutputs(facade), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
            current = Mock.Of<ISession>();
            facade.RefreshActiveSessionForTesting();
            Assert.That(ObjectTypeClient.RequireTypedOutputs(facade), Is.SameAs(current));
        }

        /// <summary>
        /// A call made before promotion waits for the selected leader and checks its delivery policy before dispatch.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task TypedProxyWaitsForLeaderBeforeCheckingDeliveryAsync(bool requiresExplicitResolution)
        {
            ISession? current = null;
            using var store = new InMemorySharedKeyValueStore();
            var coordinator = new ClientReplicaCoordinator(
                new ClientReplicaOptions { CreateSessionAsync = _ => default },
                new StaticLeaderElection(true), store, NullRecordProtector.Instance, m_telemetry);
            await using var facade = new RedundantClientSession(coordinator, () => current);
            var proxy = new LogObjectTypeClient(facade, new NodeId(1234), m_telemetry);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<(LogRecordsDataType, ByteString)> call = proxy
                .GetRecordsAsync(default, default, 0, 0, 0, default, cts.Token).AsTask();
            Assert.That(call.IsCompleted, Is.False);

            var leader = new Mock<ISession>();
            if (requiresExplicitResolution)
            {
                leader.As<IApplicationValueDelivery>().SetupGet(s => s.TypedOutputSession)
                    .Returns((ISessionClient?)null);
            }
            var output = new LogRecordsDataType { LogRecordArray = [new LogRecord()] };
            leader.SetupGet(s => s.MessageContext).Returns(ServiceMessageContext.Create(m_telemetry));
            leader.Setup(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(), cts.Token))
                .Callback(() =>
                {
                    // A completed call must still project through its issuing session after demotion.
                    current = null;
                    facade.RefreshActiveSessionForTesting();
                })
                .ReturnsAsync(new CallResponse
                {
                    Results = [new CallMethodResult
                    {
                        OutputArguments = [Variant.FromStructure(output), Variant.From(ByteString.Empty)]
                    }]
                });
            current = leader.Object;
            facade.RefreshActiveSessionForTesting();

            if (requiresExplicitResolution)
            {
                await Assert.ThatAsync(() => call,
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
                leader.Verify(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(),
                    It.IsAny<CancellationToken>()), Times.Never);
            }
            else
            {
                (LogRecordsDataType records, _) = await call.ConfigureAwait(false);
                Assert.That(records, Is.EqualTo(output));
                leader.Verify(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(), cts.Token), Times.Once);
            }
        }

        /// <summary>
        /// A file open before promotion waits for the owner and sends exactly one Open to that leader.
        /// </summary>
        [Test]
        public async Task FileOpenWaitsForLeaderAsync()
        {
            ISession? current = null;
            using var store = new InMemorySharedKeyValueStore();
            var coordinator = new ClientReplicaCoordinator(
                new ClientReplicaOptions { CreateSessionAsync = _ => default },
                new StaticLeaderElection(true), store, NullRecordProtector.Instance, m_telemetry);
            await using var facade = new RedundantClientSession(coordinator, () => current);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var file = new FileTypeClient(facade, new NodeId(42), m_telemetry);
            Task<uint> opening = file.OpenOwnedAsync(1, timeout.Token).AsTask();
            Assert.That(opening.IsCompleted, Is.False);
            var leader = new Mock<ISession>();
            leader.SetupGet(s => s.MessageContext).Returns(ServiceMessageContext.Create(m_telemetry));
            leader.Setup(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(), timeout.Token))
                .ReturnsAsync(new CallResponse
                {
                    Results = [new CallMethodResult { OutputArguments = [Variant.From(7u)] }]
                });
            current = leader.Object;
            facade.RefreshActiveSessionForTesting();
            Assert.That(await opening.ConfigureAwait(false), Is.EqualTo(7u));
            leader.Verify(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(), timeout.Token), Times.Once);
        }

        /// <summary>
        /// Cancelling a typed method before promotion must not leave a pending dispatch behind.
        /// </summary>
        [Test]
        public async Task TypedProxyCancelsWhileWaitingForLeaderAsync()
        {
            ISession? current = null;
            using var store = new InMemorySharedKeyValueStore();
            var coordinator = new ClientReplicaCoordinator(
                new ClientReplicaOptions { CreateSessionAsync = _ => default },
                new StaticLeaderElection(true), store, NullRecordProtector.Instance, m_telemetry);
            await using var facade = new RedundantClientSession(coordinator, () => current);
            var proxy = new LogObjectTypeClient(facade, new NodeId(1234), m_telemetry);
            using var cts = new CancellationTokenSource();
            Task<(LogRecordsDataType, ByteString)> call = proxy
                .GetRecordsAsync(default, default, 0, 0, 0, default, cts.Token).AsTask();
            Assert.That(call.IsCompleted, Is.False);
            cts.Cancel();
            await Assert.ThatAsync(() => call.WaitAsync(TimeSpan.FromSeconds(10)),
                Throws.InstanceOf<OperationCanceledException>());

            var leader = new Mock<ISession>();
            current = leader.Object;
            facade.RefreshActiveSessionForTesting();
            leader.Verify(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Method fallback stops before dispatch if leadership passes to a session that requires explicit resolution.
        /// </summary>
        [Test]
        public async Task TypedFallbackCannotSwitchToExplicitLeaderAsync()
        {
            var first = new Mock<ISession>();
            var second = new Mock<ISession>();
            second.As<IApplicationValueDelivery>().SetupGet(s => s.TypedOutputSession).Returns((ISessionClient?)null);
            ISession current = first.Object;
            using var store = new InMemorySharedKeyValueStore();
            var coordinator = new ClientReplicaCoordinator(
                new ClientReplicaOptions { CreateSessionAsync = _ => default },
                new StaticLeaderElection(true), store, NullRecordProtector.Instance, m_telemetry);
            await using var facade = new RedundantClientSession(coordinator, () => current);
            first.SetupGet(s => s.MessageContext).Returns(ServiceMessageContext.Create(m_telemetry));
            first.Setup(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CallResponse
                {
                    Results = [new CallMethodResult { StatusCode = StatusCodes.BadMethodInvalid }]
                });
            first.Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(
                null, It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()))
                .Callback(() =>
                {
                    current = second.Object;
                    facade.RefreshActiveSessionForTesting();
                })
                .ReturnsAsync(new TranslateBrowsePathsToNodeIdsResponse
                {
                    Results = [new BrowsePathResult
                    {
                        Targets = [new BrowsePathTarget
                        {
                            TargetId = new NodeId(12345),
                            RemainingPathIndex = uint.MaxValue
                        }]
                    }]
                });
            var proxy = new LogObjectTypeClient(facade, new NodeId(1234), m_telemetry);
            await Assert.ThatAsync(
                async () => await proxy.GetRecordsAsync(default, default, 0, 0, 0, default).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
            first.Verify(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(),
                It.IsAny<CancellationToken>()), Times.Once);
            second.Verify(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task AsyncCallBlocksUntilLeadershipHasLiveSessionAsync()
        {
            ISession? current = null;
            using var store = new InMemorySharedKeyValueStore();
            var coordinator = new ClientReplicaCoordinator(
                new ClientReplicaOptions { CreateSessionAsync = _ => default },
                new StaticLeaderElection(true),
                store,
                NullRecordProtector.Instance,
                m_telemetry
            );
            await using var facade = new RedundantClientSession(coordinator, () => current);
            var response = new ReadResponse();
            var session = new Mock<ISession>(MockBehavior.Strict);
            session
                .Setup(s =>
                    s.ReadAsync(
                        null,
                        0,
                        TimestampsToReturn.Neither,
                        It.IsAny<ArrayOf<ReadValueId>>(),
                        It.IsAny<CancellationToken>()
                    )
                )
                .Returns(new ValueTask<ReadResponse>(response));

            Task<ReadResponse> readTask = facade
                .ReadAsync(null, 0, TimestampsToReturn.Neither, [], CancellationToken.None)
                .AsTask();
            Assert.That(readTask.IsCompleted, Is.False);

            current = session.Object;
            facade.RefreshActiveSessionForTesting();

            Assert.That(await readTask.ConfigureAwait(false), Is.SameAs(response));
            session.VerifyAll();
        }

        [Test]
        public async Task ConcurrentAsyncCallsUseNewSessionAfterLiveSwapAsync()
        {
            ISession? current = null;
            using var store = new InMemorySharedKeyValueStore();
            var coordinator = new ClientReplicaCoordinator(
                new ClientReplicaOptions { CreateSessionAsync = _ => default },
                new StaticLeaderElection(true),
                store,
                NullRecordProtector.Instance,
                m_telemetry);
            var first = new Mock<ISession>();
            var second = new Mock<ISession>();
            var response = new ReadResponse();
            second
                .Setup(session => session.ReadAsync(
                    null,
                    0,
                    TimestampsToReturn.Neither,
                    It.IsAny<ArrayOf<ReadValueId>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ReadResponse>(response));
            current = first.Object;
            await using var facade = new RedundantClientSession(coordinator, () => current);

            current = second.Object;
            facade.RefreshActiveSessionForTesting();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<ReadResponse>[] calls = Enumerable.Range(0, 16)
                .Select(_ => Task.Run(
                    async () => await facade
                        .ReadAsync(null, 0, TimestampsToReturn.Neither, [], cts.Token)
                        .ConfigureAwait(false)))
                .ToArray();
            ReadResponse[] results = await Task.WhenAll(calls).ConfigureAwait(false);

            Assert.That(results, Is.All.SameAs(response));
            second.Verify(
                session => session.ReadAsync(
                    null,
                    0,
                    TimestampsToReturn.Neither,
                    It.IsAny<ArrayOf<ReadValueId>>(),
                    It.IsAny<CancellationToken>()),
                Times.Exactly(calls.Length));
            first.Verify(
                session => session.ReadAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<double>(),
                    It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<ReadValueId>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task FailedRememberedValueApplicationKeepsPreviousSessionAsync()
        {
            using var store = new InMemorySharedKeyValueStore();
            var coordinator = new ClientReplicaCoordinator(
                new ClientReplicaOptions { CreateSessionAsync = _ => default },
                new StaticLeaderElection(true),
                store,
                NullRecordProtector.Instance,
                m_telemetry);
            var first = new Mock<ISession>();
            var second = new Mock<ISession>();
            var response = new ReadResponse();
            first
                .Setup(session => session.ReadAsync(
                    null,
                    0,
                    TimestampsToReturn.Neither,
                    It.IsAny<ArrayOf<ReadValueId>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ReadResponse>(response));
            second
                .SetupSet(session => session.DeleteSubscriptionsOnClose = true)
                .Throws(new InvalidOperationException("remembered value failed"));
            ISession? current = first.Object;
            await using var facade = new RedundantClientSession(coordinator, () => current);
            facade.DeleteSubscriptionsOnClose = true;

            current = second.Object;
            InvalidOperationException? exception = Assert.Throws<InvalidOperationException>(
                facade.RefreshActiveSessionForTesting);
            ReadResponse result = await facade
                .ReadAsync(null, 0, TimestampsToReturn.Neither, [], CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(exception!.Message, Is.EqualTo("remembered value failed"));
            Assert.That(facade.Current, Is.SameAs(first.Object));
            Assert.That(result, Is.SameAs(response));
        }

        [Test]
        public async Task EarlierConcurrentRefreshCannotReplaceLaterAppliedSessionAsync()
        {
            using var store = new InMemorySharedKeyValueStore();
            var coordinator = new ClientReplicaCoordinator(
                new ClientReplicaOptions { CreateSessionAsync = _ => default },
                new StaticLeaderElection(true),
                store,
                NullRecordProtector.Instance,
                m_telemetry);
            var first = new Mock<ISession>();
            var second = new Mock<ISession>();
            ISession? current = first.Object;
            using var staleObserved = new ManualResetEventSlim();
            using var releaseStale = new ManualResetEventSlim();
            int blockNextRefresh = 0;
            ISession? AccessCurrent()
            {
                ISession? observed = current;
                if (Interlocked.Exchange(ref blockNextRefresh, 0) == 1)
                {
                    staleObserved.Set();
                    if (!releaseStale.Wait(TimeSpan.FromSeconds(10)))
                    {
                        throw new TimeoutException("The stale refresh was not released.");
                    }
                }
                return observed;
            }

            await using var facade = new RedundantClientSession(coordinator, AccessCurrent);
            Volatile.Write(ref blockNextRefresh, 1);
            Task staleRefresh = Task.Run(facade.RefreshActiveSessionForTesting);
            Assert.That(staleObserved.Wait(TimeSpan.FromSeconds(10)), Is.True);

            current = second.Object;
            facade.RefreshActiveSessionForTesting();
            releaseStale.Set();
            await staleRefresh.ConfigureAwait(false);

            Assert.That(facade.Current, Is.SameAs(second.Object));
        }

        [Test]
        public async Task SyncMemberThrowsBadInvalidStateBeforeLeadershipAsync()
        {
            using var store = new InMemorySharedKeyValueStore();
            var coordinator = new ClientReplicaCoordinator(
                new ClientReplicaOptions { CreateSessionAsync = _ => default },
                new StaticLeaderElection(false),
                store,
                NullRecordProtector.Instance,
                m_telemetry
            );
            await using var facade = new RedundantClientSession(coordinator, () => null);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(() => _ = facade.SessionName)!;
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public async Task AddRedundantClientSessionResolvesIsessionAndDisposesCoordinatorAsync()
        {
            var election = new DisposableLeaderElection(false);
            var services = new ServiceCollection();
            services.AddSingleton(m_telemetry);
            services.AddSingleton<ISharedKeyValueStore>(_ => new InMemorySharedKeyValueStore());
            services.AddSingleton<ILeaderElection>(election);
            services.AddRedundantClientSession(options =>
            {
                options.NodeId = "replica-a";
                options.CreateSessionAsync = _ => default;
            });

            await using ServiceProvider provider = services.BuildServiceProvider();
            ISession session = provider.GetRequiredService<ISession>();

            Assert.That(session, Is.InstanceOf<RedundantClientSession>());
            await provider.DisposeAsync().ConfigureAwait(false);
            Assert.That(election.Disposed, Is.True);
        }

        [Test]
        public void AddRedundantClientSessionSurfacesFailClosedProtectorRequirement()
        {
            var services = new ServiceCollection();
            services.AddSingleton(m_telemetry);
            services.AddSingleton<ISharedKeyValueStore>(new FakeNetworkedStore());
            services.AddSingleton<ILeaderElection>(new StaticLeaderElection(false));
            services.AddRedundantClientSession(options => options.CreateSessionAsync = _ => default);

            using ServiceProvider provider = services.BuildServiceProvider();

            Assert.That(() => provider.GetRequiredService<RedundantClientSession>(), Throws.InvalidOperationException);
        }

        private sealed class DisposableLeaderElection : ILeaderElection
        {
            public DisposableLeaderElection(bool isLeader)
            {
                IsLeader = isLeader;
            }

            public bool IsLeader { get; }

            public bool Disposed { get; private set; }

            public event Action<bool>? LeadershipChanged;

            public void Start()
            {
                LeadershipChanged?.Invoke(IsLeader);
            }

            public ValueTask<bool> TryAcquireOrRenewAsync(CancellationToken ct = default)
            {
                return new(IsLeader);
            }

            public ValueTask DisposeAsync()
            {
                Disposed = true;
                return default;
            }
        }

        private sealed class FakeNetworkedStore : ISharedKeyValueStore
        {
            public ValueTask<(bool Found, ByteString Value)> TryGetAsync(string key, CancellationToken ct = default)
            {
                return new((false, default));
            }

            public ValueTask SetAsync(string key, ByteString value, CancellationToken ct = default)
            {
                return default;
            }

            public ValueTask<bool> CompareAndSwapAsync(
                string key,
                ByteString expected,
                ByteString value,
                CancellationToken ct = default
            )
            {
                return new(true);
            }

            public ValueTask<bool> DeleteAsync(string key, CancellationToken ct = default)
            {
                return new(true);
            }

            public async IAsyncEnumerable<KeyValuePair<string, ByteString>> ScanAsync(
                string keyPrefix,
                [EnumeratorCancellation] CancellationToken ct = default
            )
            {
                await Task.CompletedTask.ConfigureAwait(false);
                yield break;
            }

            public async IAsyncEnumerable<KeyValueChange> WatchAsync(
                string keyPrefix,
                [EnumeratorCancellation] CancellationToken ct = default
            )
            {
                await Task.CompletedTask.ConfigureAwait(false);
                yield break;
            }
        }
    }
}
