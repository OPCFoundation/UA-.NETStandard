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

                TaskCompletionSource<bool> release = store.Hold();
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

                release.SetResult(true);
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
        }

        /// <summary>
        /// Keeps the saved values and can delay the next ones.
        /// </summary>
        private sealed class HeldUrisVersionStore : IUrisVersionStore
        {
            public List<uint> Saved { get; } = [];

            public TaskCompletionSource<bool> Hold()
            {
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref m_release, release);
                return release;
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
