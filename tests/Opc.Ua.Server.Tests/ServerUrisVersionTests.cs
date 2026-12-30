// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Part 5 §6.3.1: every change of the ServerArray or the NamespaceArray raises
    /// Server.UrisVersion, a VersionTime (Part 4 §7.43) that is not 0 and grows.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [NonParallelizable]
    public class ServerUrisVersionTests
    {
        private ServerFixture<StandardServer> m_fixture = null!;
        private StandardServer m_server = null!;
        private uint m_versionTimeBeforeStart;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_versionTimeBeforeStart = ServerUrisVersion.ToVersionTime(DateTime.UtcNow);
            m_fixture = new ServerFixture<StandardServer>(t => new StandardServer(t));
            m_server = await m_fixture.StartAsync().ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            await m_fixture.StopAsync().ConfigureAwait(false);
        }

        [Test]
        public void ToVersionTimeCountsSecondsSince2000()
        {
            Assert.That(
                ServerUrisVersion.ToVersionTime(new DateTime(2000, 1, 1, 0, 1, 40, DateTimeKind.Utc)),
                Is.EqualTo(100u));
            Assert.That(
                ServerUrisVersion.ToVersionTime(new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                Is.EqualTo(1u),
                "0 means no version information.");
            Assert.That(
                ServerUrisVersion.ToVersionTime(new DateTime(1999, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                Is.EqualTo(1u));
        }

        [Test]
        public void UrisVersionStartsAtServerStartTime()
        {
            uint value = ReadUrisVersion();

            Assert.That(value, Is.GreaterThanOrEqualTo(m_versionTimeBeforeStart));
            Assert.That(value, Is.LessThanOrEqualTo(ServerUrisVersion.ToVersionTime(DateTime.UtcNow) + 60));
        }

        [Test]
        public void UrisVersionIsRaisedAndReportedWhenNamespaceIsRegistered()
        {
            PropertyState<uint> urisVersion = GetUrisVersion();
            uint before = ReadUrisVersion();
            int changes = 0;
            void OnStateChanged(ISystemContext context, NodeState node, NodeStateChangeMasks changeMasks)
            {
                if ((changeMasks & NodeStateChangeMasks.Value) != 0)
                {
                    changes++;
                }
            }

            string namespaceUri = "urn:opcfoundation.org:Tests:UrisVersion:" + Guid.NewGuid().ToString("N");
            var nodeManager = new Mock<IAsyncNodeManager>();
            nodeManager.Setup(x => x.NamespaceUris).Returns([]);

            urisVersion.StateChanged += OnStateChanged;
            try
            {
                m_server.CurrentInstance.NodeManager.RegisterNamespaceManager(namespaceUri, nodeManager.Object);
            }
            finally
            {
                urisVersion.StateChanged -= OnStateChanged;
                m_server.CurrentInstance.NodeManager.UnregisterNamespaceManager(namespaceUri, nodeManager.Object);
            }

            Assert.That(changes, Is.EqualTo(1), "Subscribers are notified of the new UrisVersion.");
            Assert.That(urisVersion.Value, Is.GreaterThan(before));
            Assert.That(ReadUrisVersion(), Is.EqualTo(urisVersion.Value));
        }

        /// <summary>
        /// Asynchronous alias registration reports a table change once and leaves duplicate registration unchanged.
        /// </summary>
        [Test]
        public async Task AsyncNamespaceRegistrationReportsUrisVersionOnlyForNewUriAsync()
        {
            PropertyState<uint> urisVersion = GetUrisVersion();
            uint before = ReadUrisVersion();
            int changes = 0;
            void OnStateChanged(ISystemContext context, NodeState node, NodeStateChangeMasks changeMasks)
            {
                if ((changeMasks & NodeStateChangeMasks.Value) != 0)
                {
                    changes++;
                }
            }

            string namespaceUri = "urn:opcfoundation.org:Tests:UrisVersion:Async:" + Guid.NewGuid().ToString("N");
            var manager = new Mock<IAsyncNodeManager>();
            manager.Setup(value => value.NamespaceUris).Returns([]);
            IMasterNodeManager master = m_server.CurrentInstance.NodeManager;
            urisVersion.StateChanged += OnStateChanged;
            try
            {
                await master.RegisterNamespaceManagerAsync(namespaceUri, manager.Object).ConfigureAwait(false);
                uint afterRegistration = urisVersion.Value;
                Assert.That(changes, Is.EqualTo(1));
                Assert.That(afterRegistration, Is.GreaterThan(before));

                await master.RegisterNamespaceManagerAsync(namespaceUri, manager.Object).ConfigureAwait(false);
                Assert.That(changes, Is.EqualTo(1));
                Assert.That(urisVersion.Value, Is.EqualTo(afterRegistration));
            }
            finally
            {
                urisVersion.StateChanged -= OnStateChanged;
                await master.UnregisterNamespaceManagerAsync(namespaceUri, manager.Object).ConfigureAwait(false);
            }
        }

        [Test]
        public void UrisVersionIsRaisedWhenServerUriIsAdded()
        {
            uint before = ReadUrisVersion();

            m_server.CurrentInstance.ServerUris.Append(
                "urn:opcfoundation.org:Tests:UrisVersion:Server:" + Guid.NewGuid().ToString("N"));

            uint after = ReadUrisVersion();
            Assert.That(after, Is.GreaterThan(before));
            Assert.That(ReadUrisVersion(), Is.EqualTo(after), "UrisVersion does not change without a table change.");
        }

        /// <summary>
        /// Monitored items of UrisVersion are sampled like NamespaceArray and ServerArray,
        /// so a table change no caller reported reaches them without a client Read.
        /// </summary>
        [Test]
        public void UrisVersionIsSampled()
        {
            Assert.That(GetUrisVersion().MinimumSamplingInterval, Is.GreaterThan(0));
        }

        [Test]
        public void UrisVersionIsRaisedWhileServerIsSuspended()
        {
            IServerInternal server = m_server.CurrentInstance;
            uint before = ReadUrisVersion();
            server.UpdateServerStatus(status => status.Value.State = ServerState.Suspended);
            try
            {
                Assert.That(server.IsRunning, Is.False);
                server.NamespaceUris.Append(
                    "urn:opcfoundation.org:Tests:UrisVersion:Suspended:" + Guid.NewGuid().ToString("N"));
                ServerUrisVersion.Update(server);

                Assert.That(GetUrisVersion().Value, Is.GreaterThan(before));
            }
            finally
            {
                server.UpdateServerStatus(status => status.Value.State = ServerState.Running);
            }

            Assert.That(ReadUrisVersion(), Is.GreaterThan(before));
        }

        /// <summary>
        /// With a store the value is greater than the last one of the previous run, which here
        /// is ahead of the clock, and each value is saved before it can be read.
        /// </summary>
        [Test]
        public async Task UrisVersionRisesAcrossRestartsWithAStoreAsync()
        {
            string directory = Path.Combine(Path.GetTempPath(), "UrisVersion-" + Guid.NewGuid().ToString("N"));
            string filePath = Path.Combine(directory, "server", "urisversion.txt");
            uint ahead = ServerUrisVersion.ToVersionTime(DateTime.UtcNow) + 1_000_000;
            try
            {
                var store = new FileUrisVersionStore(filePath);
                Assert.That(await store.LoadAsync().ConfigureAwait(false), Is.Zero);
                await store.SaveAsync(ahead).ConfigureAwait(false);
                uint last = ahead;
                for (int run = 0; run < 2; run++)
                {
                    var fixture = new ServerFixture<StandardServer>(t => new PersistentUrisVersionServer(t, store));
                    StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
                    try
                    {
                        uint started = ReadUrisVersion(server);
                        Assert.That(started, Is.GreaterThan(last));
                        Assert.That(await store.LoadAsync().ConfigureAwait(false), Is.EqualTo(started));

                        server.CurrentInstance.NamespaceUris.Append("urn:uris-version:" + run);
                        await ServerUrisVersion.UpdateAsync(server.CurrentInstance, CancellationToken.None)
                            .ConfigureAwait(false);
                        last = ReadUrisVersion(server);
                        Assert.That(last, Is.EqualTo(started + 1));
                        Assert.That(await store.LoadAsync().ConfigureAwait(false), Is.EqualTo(last));

                        // the server does not stop before it has saved a change
                        server.CurrentInstance.NamespaceUris.Append("urn:uris-version:stop:" + run);
                        ServerUrisVersion.Update(server.CurrentInstance);
                        last++;
                    }
                    finally
                    {
                        await fixture.StopAsync().ConfigureAwait(false);
                    }
                    Assert.That(await store.LoadAsync().ConfigureAwait(false), Is.EqualTo(last));
                }
                Assert.That(Directory.GetFiles(Path.GetDirectoryName(filePath)!), Has.Length.EqualTo(1));
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        /// <summary>
        /// While a value is saved nothing blocks, the previous one is read but no longer
        /// accepted, and further changes are saved with one more call. What makes a Client
        /// read the new value waits for the store.
        /// </summary>
        [Test]
        public async Task UrisVersionIsReadableOnceTheStoreHasItAsync()
        {
            var store = new HeldUrisVersionStore();
            var fixture = new ServerFixture<StandardServer>(t => new PersistentUrisVersionServer(t, store));
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                IServerInternal instance = server.CurrentInstance;
                uint started = ReadUrisVersion(server);
                Assert.That(store.Saved, Is.EqualTo(new[] { started }));
                Assert.That(ServerUrisVersion.IsCurrent(instance, started), Is.True);

                store.Hold();
                instance.NamespaceUris.Append("urn:uris-version:held:0");
                Assert.That(ReadUrisVersion(server), Is.EqualTo(started));
                instance.NamespaceUris.Append("urn:uris-version:held:1");
                instance.NamespaceUris.Append("urn:uris-version:held:2");
                Assert.That(ReadUrisVersion(server), Is.EqualTo(started));
                Assert.That(ServerUrisVersion.IsCurrent(instance, started), Is.False);
                Assert.That(
                    () => ServerUrisVersion.Validate(instance, started),
                    Throws.TypeOf<ServiceResultException>());

                var manager = new Mock<IAsyncNodeManager>();
                manager.Setup(value => value.NamespaceUris).Returns([]);
                Task registration = instance.NodeManager
                    .RegisterNamespaceManagerAsync("urn:uris-version:held:3", manager.Object)
                    .AsTask();
                Task validation = ServerUrisVersion
                    .ValidateAsync(instance, started, CancellationToken.None)
                    .AsTask();
                using var cancelled = new CancellationTokenSource();
                Task cancelledValidation = ServerUrisVersion
                    .ValidateAsync(instance, started, cancelled.Token)
                    .AsTask();
                cancelled.Cancel();
                Assert.That(
                    async () => await cancelledValidation.ConfigureAwait(false),
                    Throws.InstanceOf<OperationCanceledException>());
                Assert.That(registration.IsCompleted, Is.False);
                Assert.That(validation.IsCompleted, Is.False);

                store.Release();
                await registration.ConfigureAwait(false);
                ServiceResultException? refused = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await validation.ConfigureAwait(false));
                Assert.That(refused!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
                uint current = ReadUrisVersion(server);
                Assert.That(current, Is.GreaterThan(started));
                Assert.That(ServerUrisVersion.IsCurrent(instance, current), Is.True);
                Assert.That(store.Saved[^1], Is.EqualTo(current));
                Assert.That(store.Saved, Has.Count.LessThanOrEqualTo(3));
                await instance.NodeManager
                    .UnregisterNamespaceManagerAsync("urn:uris-version:held:3", manager.Object)
                    .ConfigureAwait(false);
            }
            finally
            {
                store.Release();
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A NodeManagement Service that finds an old version after its admission refuses it
        /// once the new one can be read. It does not keep the admission until then.
        /// </summary>
        [Test]
        public async Task NodeManagementRefusesAVersionOnceTheNextOneIsReadableAsync()
        {
            var store = new HeldUrisVersionStore();
            var fixture = new ServerFixture<StandardServer>(t => new PersistentUrisVersionServer(t, store));
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                IMasterNodeManager nodeManager = server.CurrentInstance.NodeManager;
                uint started = ReadUrisVersion(server);
                store.Hold();
                server.CurrentInstance.NamespaceUris.Append("urn:uris-version:node-management");
                Task[] refused =
                [
                    nodeManager.AddNodesAsync(Context(started), [new AddNodesItem()]).AsTask(),
                    nodeManager.DeleteNodesAsync(Context(started), [new DeleteNodesItem()]).AsTask(),
                    nodeManager.AddReferencesAsync(Context(started), [new AddReferencesItem()]).AsTask(),
                    nodeManager.DeleteReferencesAsync(Context(started), [new DeleteReferencesItem()]).AsTask()
                ];

                // admitted after them
                (ArrayOf<StatusCode> results, _) = await nodeManager
                    .DeleteNodesAsync(Context(0u), [new DeleteNodesItem()])
                    .AsTask()
                    .WaitAsync(s_timeout)
                    .ConfigureAwait(false);
                Assert.That(results.Count, Is.EqualTo(1));
                Assert.That(refused, Has.All.Property(nameof(Task.IsCompleted)).False);
                Assert.That(ReadUrisVersion(server), Is.EqualTo(started));

                store.Release();
                foreach (Task service in refused)
                {
                    ServiceResultException? fault = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await service.WaitAsync(s_timeout).ConfigureAwait(false));
                    Assert.That(fault!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
                    Assert.That(ReadUrisVersion(server), Is.GreaterThan(started));
                }
            }
            finally
            {
                store.Release();
                await fixture.StopAsync().ConfigureAwait(false);
            }

            static OperationContext Context(uint urisVersion)
            {
                return new OperationContext(
                    new RequestHeader(),
                    new SecureChannelContext("UrisVersion", null, RequestEncoding.Binary)
                        .ForRequest(default, urisVersion),
                    RequestType.AddNodes,
                    RequestLifetime.None,
                    new UserIdentity());
            }
        }

        /// <summary>
        /// A handler of the change may change a table itself and wait for that version: the
        /// report of a saved value does not hold up the next save.
        /// </summary>
        [Test]
        public async Task UrisVersionHandlerMayWaitForTheNextVersionAsync()
        {
            var store = new HeldUrisVersionStore();
            var fixture = new ServerFixture<StandardServer>(t => new PersistentUrisVersionServer(t, store));
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                IMasterNodeManager nodeManager = server.CurrentInstance.NodeManager;
                uint started = ReadUrisVersion(server);
                var manager = new Mock<IAsyncNodeManager>();
                manager.Setup(value => value.NamespaceUris).Returns([]);
                var registered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int reports = 0;
                GetUrisVersion(server).StateChangedAsync += async (_, _, _, cancellationToken) =>
                {
                    if (Interlocked.Increment(ref reports) == 1)
                    {
                        await nodeManager
                            .RegisterNamespaceManagerAsync(
                                "urn:uris-version:handler", manager.Object, cancellationToken)
                            .ConfigureAwait(false);
                        registered.SetResult(true);
                    }
                };

                await nodeManager
                    .RegisterNamespaceManagerAsync("urn:uris-version:handled", manager.Object)
                    .AsTask()
                    .WaitAsync(s_timeout)
                    .ConfigureAwait(false);
                await registered.Task.WaitAsync(s_timeout).ConfigureAwait(false);

                uint current = ReadUrisVersion(server);
                Assert.That(current, Is.GreaterThanOrEqualTo(started + 2));
                Assert.That(ServerUrisVersion.IsCurrent(server.CurrentInstance, current), Is.True);
                Assert.That(store.Saved[^1], Is.EqualTo(current));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A change whose report failed is not lost: the next read reports it again.
        /// </summary>
        [Test]
        public async Task UrisVersionReportThatFailedIsRepeatedAsync()
        {
            var store = new HeldUrisVersionStore();
            var fixture = new ServerFixture<StandardServer>(t => new PersistentUrisVersionServer(t, store));
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                var manager = new Mock<IAsyncNodeManager>();
                manager.Setup(value => value.NamespaceUris).Returns([]);
                var repeated = new TaskCompletionSource<NodeStateChangeMasks>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                int reports = 0;
                GetUrisVersion(server).StateChangedAsync += (_, _, changes, _) =>
                {
                    if (Interlocked.Increment(ref reports) == 1)
                    {
                        throw new InvalidOperationException("The report failed.");
                    }
                    repeated.TrySetResult(changes);
                    return default;
                };
                await server.CurrentInstance.NodeManager
                    .RegisterNamespaceManagerAsync("urn:uris-version:unreported", manager.Object)
                    .ConfigureAwait(false);

                using var timeout = new CancellationTokenSource(s_timeout);
                while (!repeated.Task.IsCompleted)
                {
                    ReadUrisVersion(server);
                    await Task.Delay(10, timeout.Token).ConfigureAwait(false);
                }
                Assert.That(
                    await repeated.Task.ConfigureAwait(false) & NodeStateChangeMasks.Value,
                    Is.EqualTo(NodeStateChangeMasks.Value));
                ReadUrisVersion(server);
                Assert.That(Volatile.Read(ref reports), Is.EqualTo(2));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The result of adding a NodeManager names a report that failed, and can retry it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task NodeManagerLifecycleRetriesTheReportOfTheUrisVersionAsync(bool hasStore)
        {
            var store = new HeldUrisVersionStore();
            var fixture = new ServerFixture<StandardServer>(
                t => hasStore ? new PersistentUrisVersionServer(t, store) : new StandardServer(t));
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                uint started = ReadUrisVersion(server);
                var failure = new InvalidOperationException("The report failed.");
                int reports = 0;
                GetUrisVersion(server).StateChangedAsync += (_, _, _, _) =>
                    Interlocked.Increment(ref reports) == 1 ? throw failure : default;

                LifecycleResult result = await server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Add(new EmptyNodeManagerFactory("urn:uris-version:lifecycle"))])
                    .ConfigureAwait(false);

                uint current = ReadUrisVersion(server);
                Assert.That(current, Is.GreaterThan(started));
                Assert.That(result.Issues.Count, Is.EqualTo(1));
                Assert.That(result.Issues[0].Stage, Is.EqualTo(NodeManagerReconciliationStage.Namespaces));
                Assert.That(result.Issues[0].InitialFailure, Is.SameAs(failure));
                Assert.That(result.Issues[0].IsRetryable, Is.True);

                await result.RetryReconciliationAsync().ConfigureAwait(false);
                Assert.That(result.Issues.Count, Is.Zero);
                Assert.That(Volatile.Read(ref reports), Is.EqualTo(2));
                Assert.That(ReadUrisVersion(server), Is.EqualTo(current));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A stop that is cancelled while it waits for the store ends, and keeps the address
        /// space for the next attempt.
        /// </summary>
        [Test]
        public async Task CancelledStopKeepsTheServerUntilTheUrisVersionIsSavedAsync()
        {
            var store = new HeldUrisVersionStore();
            using var cancellation = new CancellationTokenSource();
            var fixture = new ServerFixture<PersistentUrisVersionServer>(t => new PersistentUrisVersionServer(t, store)
            {
                SessionManagerFactory = new CancellingSessionManagerFactory(cancellation)
            });
            PersistentUrisVersionServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                IServerInternal instance = server.CurrentInstance;
                uint started = ReadUrisVersion(server);
                store.Hold();
                instance.NamespaceUris.Append("urn:uris-version:cancelled-stop");
                ServerUrisVersion.Update(instance);

                // StopAsync only cancels the wait of its caller
                AggregateException? failure = await Assert.ThrowsAsync<AggregateException>(
                    async () => await server.ShutdownAsync(cancellation.Token)
                        .AsTask()
                        .WaitAsync(s_timeout)
                        .ConfigureAwait(false));
                Assert.That(cancellation.IsCancellationRequested, Is.True);
                Assert.That(
                    failure!.Flatten().InnerExceptions,
                    Has.All.InstanceOf<OperationCanceledException>());
                Assert.That(server.CurrentInstance, Is.SameAs(instance));
                Assert.That(ReadUrisVersion(server), Is.EqualTo(started));

                store.Release();
                await server.StopAsync().AsTask().WaitAsync(s_timeout).ConfigureAwait(false);
                Assert.That(store.Saved[^1], Is.GreaterThan(started));
                Assert.That(() => server.CurrentInstance, Throws.TypeOf<ServiceResultException>());
            }
            finally
            {
                store.Release();
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A store that fails is no reason not to start: the value is that of the clock.
        /// </summary>
        [Test]
        public async Task UrisVersionFollowsTheClockWhenTheStoreFailsAsync()
        {
            var store = new Mock<IUrisVersionStore>();
            store.Setup(value => value.LoadAsync(It.IsAny<CancellationToken>()))
                .Throws(new InvalidDataException("damaged"));
            store.Setup(value => value.SaveAsync(It.IsAny<uint>(), It.IsAny<CancellationToken>()))
                .Throws(new IOException("disk full"));
            uint before = ServerUrisVersion.ToVersionTime(DateTime.UtcNow);
            var fixture = new ServerFixture<StandardServer>(t => new PersistentUrisVersionServer(t, store.Object));
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                uint started = ReadUrisVersion(server);
                Assert.That(started, Is.GreaterThanOrEqualTo(before));
                Assert.That(started, Is.LessThanOrEqualTo(ServerUrisVersion.ToVersionTime(DateTime.UtcNow)));

                server.CurrentInstance.NamespaceUris.Append("urn:uris-version:failing-store");
                await ServerUrisVersion.UpdateAsync(server.CurrentInstance, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(ReadUrisVersion(server), Is.GreaterThan(started));
                store.Verify(value => value.LoadAsync(It.IsAny<CancellationToken>()), Times.Once);
                store.Verify(
                    value => value.SaveAsync(It.IsAny<uint>(), It.IsAny<CancellationToken>()), Times.AtLeast(2));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task FileUrisVersionStoreRefusesOtherContentAsync()
        {
            string filePath = Path.GetTempFileName();
            try
            {
                var store = new FileUrisVersionStore(filePath);
                await Assert.ThrowsAsync<InvalidDataException>(LoadAsync, "empty");
                File.WriteAllText(filePath, "-5");
                await Assert.ThrowsAsync<InvalidDataException>(LoadAsync);
                File.WriteAllText(filePath, "42\r\n");
                Assert.That(await LoadAsync().ConfigureAwait(false), Is.EqualTo(42));
                await store.SaveAsync(uint.MaxValue).ConfigureAwait(false);
                Assert.That(await LoadAsync().ConfigureAwait(false), Is.EqualTo(uint.MaxValue));

                async Task<uint> LoadAsync()
                {
                    return await store.LoadAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                File.Delete(filePath);
            }
            Assert.That(() => new FileUrisVersionStore(null!), Throws.ArgumentException);
        }

        [Test]
        public void AddPersistentUrisVersionRegistersTheStore()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOpcUa()
                .AddServer(options => options.ApplicationName = "UrisVersionServer")
                .AddPersistentUrisVersion("urisversion.txt");
            using ServiceProvider provider = services.BuildServiceProvider();

            Assert.That(provider.GetService<IUrisVersionStore>(), Is.InstanceOf<FileUrisVersionStore>());
            Assert.That(
                () => OpcUaServerBuilderExtensions.AddPersistentUrisVersion(null!, "urisversion.txt"),
                Throws.ArgumentNullException);
        }

        private sealed class PersistentUrisVersionServer : StandardServer
        {
            public PersistentUrisVersionServer(ITelemetryContext telemetry, IUrisVersionStore store)
                : base(telemetry)
            {
                Services.AddSingleton(store);
            }

            public ValueTask ShutdownAsync(CancellationToken cancellationToken)
            {
                return OnServerStoppingAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Keeps the saved values and can delay the next ones.
        /// </summary>
        private sealed class HeldUrisVersionStore : IUrisVersionStore
        {
            public List<uint> Saved { get; } = [];

            /// <summary>
            /// Delays the next values until <see cref="Release"/>.
            /// </summary>
            public void Hold()
            {
                Volatile.Write(
                    ref m_release,
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            /// <summary>
            /// Can be called again, so that a test that failed does not wait for the store
            /// while it stops the server.
            /// </summary>
            public void Release()
            {
                Volatile.Read(ref m_release)?.TrySetResult(true);
            }

            public ValueTask<uint> LoadAsync(CancellationToken cancellationToken = default)
            {
                return new ValueTask<uint>(0u);
            }

            public async ValueTask SaveAsync(uint urisVersion, CancellationToken cancellationToken = default)
            {
                if (Volatile.Read(ref m_release) is { } release)
                {
                    await release.Task.ConfigureAwait(false);
                }
                Saved.Add(urisVersion);
            }

            private TaskCompletionSource<bool>? m_release;
        }

        /// <summary>
        /// Cancels the stop of the server once the Sessions are closed, which is the last
        /// step before the server waits for the store.
        /// </summary>
        private sealed class CancellingSessionManagerFactory(CancellationTokenSource cancellation) :
            ISessionManagerFactory
        {
            public SessionManager Create(
                IServerInternal server,
                ApplicationConfiguration configuration,
                TimeProvider timeProvider,
                Func<string, Certificate?> serverCertificateProvider)
            {
                return new CancellingSessionManager(server, configuration, timeProvider, cancellation);
            }
        }

        private sealed class CancellingSessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            TimeProvider timeProvider,
            CancellationTokenSource cancellation) : SessionManager(server, configuration, timeProvider)
        {
            public override async ValueTask ShutdownAsync(CancellationToken cancellationToken = default)
            {
                await base.ShutdownAsync(cancellationToken).ConfigureAwait(false);
                cancellation.Cancel();
            }
        }

        private sealed class EmptyNodeManagerFactory(string namespaceUri) : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => [namespaceUri];

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<IAsyncNodeManager>(
                    new EmptyNodeManager(server, configuration, namespaceUri));
            }
        }

        private sealed class EmptyNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            string namespaceUri) : AsyncCustomNodeManager(server, configuration, namespaceUri);

        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

        private PropertyState<uint> GetUrisVersion()
        {
            return GetUrisVersion(m_server);
        }

        private static PropertyState<uint> GetUrisVersion(StandardServer server)
        {
            ServerObjectState serverObject = server.CurrentInstance.ServerNodeManager
                .FindPredefinedNode<ServerObjectState>(ObjectIds.Server);
            Assert.That(serverObject?.UrisVersion, Is.Not.Null);
            return serverObject!.UrisVersion!;
        }

        private uint ReadUrisVersion()
        {
            return ReadUrisVersion(m_server);
        }

        private static uint ReadUrisVersion(StandardServer server)
        {
            var value = new DataValue();
            ServiceResult result = GetUrisVersion(server).ReadAttribute(
                server.CurrentInstance.DefaultSystemContext,
                Attributes.Value,
                default,
                default,
                ref value);
            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.That(value.WrappedValue.TryGetValue(out uint version), Is.True);
            return version;
        }
    }
}
