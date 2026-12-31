// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Lds.Server;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Lds.Tests
{
    /// <summary>
    /// Registrations without a semaphore file after a restart of the LDS: they are
    /// restored from the persistence file until their lifetime ends.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("DiscoveryServices")]
    [NonParallelizable]
    public sealed class LdsRestartTests
    {
        [SetUp]
        public void SetUp()
        {
            m_directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(m_directory);
            m_storePath = Path.Combine(m_directory, "registrations.json");
            m_clock = new TestClock();
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(m_directory, true);
        }

        [Description("Servers register online and offline, the LDS restarts before the re-registration timeout: only the online ones are listed, with the registered values.")]
        [Test]
        [Property("Compliance", "Discovery Register | 015")]
        [Property("Compliance", "Discovery Accept Registrations | 025")]
        public async Task FindServersReturnsOnlineServersAfterRestartAsync()
        {
            string pkiRoot = Path.Combine(m_directory, "pki");
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var servers = new List<RegisteredServer>();
            string ldsUri;

            using (RegisteredServerStore store = CreateStore())
            {
                await using RunningLds lds = await RunningLds.StartAsync(store, pkiRoot).ConfigureAwait(false);
                ldsUri = lds.ApplicationUri;

                // the LDS checks the ServerUri against the certificate, so every pseudo
                // server registers with its own one. The first and the last go offline.
                for (int ii = 0; ii < 4; ii++)
                {
                    using var client = new ClientFixture(telemetry: telemetry);
                    await client.LoadClientConfigurationAsync(pkiRoot, "Pseudo" + ii).ConfigureAwait(false);
                    using RegistrationClient registration = await LdsTestFixture.CreateRegistrationClientAsync(
                        client.Config, lds.Url, telemetry).ConfigureAwait(false);

                    RegisteredServer server = NewServer(client.Config.ApplicationUri!, ii);
                    servers.Add(server);
                    await registration.RegisterServerAsync(null, server, CancellationToken.None).ConfigureAwait(false);
                    if (ii is 0 or 3)
                    {
                        server.IsOnline = false;
                        await registration.RegisterServerAsync(null, server, CancellationToken.None).ConfigureAwait(false);
                    }
                }

                ApplicationDescription[] before = await FindServersAsync(lds, telemetry).ConfigureAwait(false);
                Assert.That(before, Has.Length.EqualTo(3));
            }

            m_clock.Advance(TimeSpan.FromMinutes(9));
            using (RegisteredServerStore store = CreateStore())
            {
                await using RunningLds lds = await RunningLds.StartAsync(store, pkiRoot).ConfigureAwait(false);
                ApplicationDescription[] found = await FindServersAsync(lds, telemetry).ConfigureAwait(false);

                Assert.That(
                    found.Select(s => s.ApplicationUri),
                    Is.EquivalentTo(new[] { ldsUri, servers[1].ServerUri, servers[2].ServerUri }));
                foreach (RegisteredServer expected in new[] { servers[1], servers[2] })
                {
                    ApplicationDescription actual = found.Single(s => s.ApplicationUri == expected.ServerUri);
                    Assert.That(actual.ProductUri, Is.EqualTo(expected.ProductUri));
                    Assert.That(actual.ApplicationName, Is.EqualTo(expected.ServerNames[0]));
                    Assert.That(actual.ApplicationType, Is.EqualTo(expected.ServerType));
                    Assert.That(actual.GatewayServerUri, Is.EqualTo(expected.GatewayServerUri));
                    Assert.That(actual.DiscoveryUrls.ToArray(), Is.EqualTo(expected.DiscoveryUrls.ToArray()));
                }

                // the restart did not extend the lifetime.
                store.Prune(m_clock.Advance(TimeSpan.FromMinutes(2)));
                found = await FindServersAsync(lds, telemetry).ConfigureAwait(false);
                Assert.That(found.Select(s => s.ApplicationUri), Is.EqualTo(new[] { ldsUri }));
            }
        }

        [Description("After an LDS-ME restart FindServersOnNetwork lists only the LDS-ME, and lastCounterResetTime is the time of the restart. The multicast layer is a stand-in that reports the own announcement, real mDNS traffic is not checked.")]
        [Test]
        [Property("Compliance", "Discovery Accept Registrations | 008")]
        public async Task FindServersOnNetworkReturnsOnlyLdsMeAfterRestartAsync()
        {
            string pkiRoot = Path.Combine(m_directory, "pki");
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var client = new ClientFixture(telemetry: telemetry);
            await client.LoadClientConfigurationAsync(pkiRoot).ConfigureAwait(false);
            RegisteredServer server = NewServer(client.Config.ApplicationUri!, 0);
            DateTimeUtc resetBefore;

            using (RegisteredServerStore store = CreateStore())
            {
                await using RunningLds lds = await RunningLds
                    .StartAsync(store, pkiRoot, multicast: true).ConfigureAwait(false);
                using RegistrationClient registration = await LdsTestFixture.CreateRegistrationClientAsync(
                    client.Config, lds.Url, telemetry).ConfigureAwait(false);
                await RegisterServer2Async(registration, server).ConfigureAwait(false);

                (string[] names, resetBefore) = await FindServersOnNetworkAsync(lds, telemetry).ConfigureAwait(false);
                Assert.That(names, Is.EquivalentTo(new[] { kLdsMeName, "Pseudo" }));
            }

            DateTime restartTime = m_clock.Advance(TimeSpan.FromMinutes(5));
            using (RegisteredServerStore store = CreateStore())
            {
                await using RunningLds lds = await RunningLds
                    .StartAsync(store, pkiRoot, multicast: true).ConfigureAwait(false);

                (string[] names, DateTimeUtc reset) = await FindServersOnNetworkAsync(lds, telemetry)
                    .ConfigureAwait(false);
                Assert.That(names, Is.EqualTo(new[] { kLdsMeName }));
                Assert.That(reset.ToDateTime(), Is.EqualTo(restartTime));
                Assert.That(reset, Is.GreaterThan(resetBefore));

                // the server is known, but it is announced only when it registers again.
                ApplicationDescription[] found = await FindServersAsync(lds, telemetry).ConfigureAwait(false);
                Assert.That(found.Select(s => s.ApplicationUri), Does.Contain(server.ServerUri));
                using RegistrationClient registration = await LdsTestFixture.CreateRegistrationClientAsync(
                    client.Config, lds.Url, telemetry).ConfigureAwait(false);
                await RegisterServer2Async(registration, server).ConfigureAwait(false);
                (names, _) = await FindServersOnNetworkAsync(lds, telemetry).ConfigureAwait(false);
                Assert.That(names, Is.EquivalentTo(new[] { kLdsMeName, "Pseudo" }));
            }
        }

        [Description("The time of the last register call survives several restarts; an expired registration is dropped from the file when it is loaded.")]
        [Test]
        public async Task RestartDoesNotExtendLifetimeAsync()
        {
            DateTime registered = m_clock.Now;
            using (RegisteredServerStore store = CreateStore())
            {
                await store.RegisterAsync(NewServer("urn:test:server", 0), null).ConfigureAwait(false);
            }

            for (int ii = 0; ii < 2; ii++)
            {
                m_clock.Advance(TimeSpan.FromMinutes(5));
                using RegisteredServerStore restarted = CreateStore();
                Assert.That(restarted.Snapshot().Single().LastSeenUtc, Is.EqualTo(registered));
                restarted.Prune(m_clock.Now);
                Assert.That(restarted.Snapshot(), Has.Count.EqualTo(1));
            }

            m_clock.Advance(TimeSpan.FromTicks(1));
            using RegisteredServerStore expired = CreateStore();
            Assert.That(expired.Snapshot(), Is.Empty);
            Assert.That(File.ReadAllText(m_storePath), Does.Not.Contain("urn:test:server"));
        }

        [Description("After a restart a server is announced on the network again when it registers without an mDNS configuration, also when its saved configuration has no name or capabilities.")]
        [TestCase("Pseudo", "DA")]
        [TestCase(null, "DA")]
        [TestCase("Pseudo", null)]
        [TestCase(null, null)]
        public async Task PlainRegistrationRestoresNetworkRecordsAfterRestartAsync(string? name, string? capability)
        {
            RegisteredServer server = NewServer("urn:test:server", 0);
            var configuration = new MdnsDiscoveryConfiguration
            {
                MdnsServerName = name,
                ServerCapabilities = capability == null ? [] : [capability]
            };
            IReadOnlyList<ServerOnNetworkRecord> before;
            using (RegisteredServerStore store = CreateStore())
            {
                await store.RegisterAsync(server, configuration).ConfigureAwait(false);
                before = store.SnapshotNetworkRecords();
                Assert.That(before, Is.Not.Empty);
            }

            using RegisteredServerStore restarted = CreateStore();
            Assert.That(restarted.SnapshotNetworkRecords(), Is.Empty);
            await restarted.RegisterAsync(server, null).ConfigureAwait(false);
            Assert.That(
                restarted.SnapshotNetworkRecords().Select(r => (r.ServerName, r.DiscoveryUrl)),
                Is.EqualTo(before.Select(r => (r.ServerName, r.DiscoveryUrl))));
        }

        [Description("A saved time in the future, for example because the clock was set back, counts as the time of the restart.")]
        [Test]
        public async Task FutureTimeDoesNotExtendLifetimeAsync()
        {
            using (RegisteredServerStore store = CreateStore())
            {
                await store.RegisterAsync(NewServer("urn:test:server", 0), null).ConfigureAwait(false);
            }

            DateTime restart = m_clock.Advance(-TimeSpan.FromDays(1));
            using (RegisteredServerStore store = CreateStore())
            {
                Assert.That(store.Snapshot().Single().LastSeenUtc, Is.EqualTo(restart));
            }

            m_clock.Advance(TimeSpan.FromMinutes(11));
            using RegisteredServerStore expired = CreateStore();
            Assert.That(expired.Snapshot(), Is.Empty);
        }

        [Description("A file of an older version has no times: its semaphore registrations are restored, an entry without a time and a semaphore file is ignored.")]
        [Test]
        public void FileOfOlderVersionIsRead()
        {
            string semaphore = Path.Combine(m_directory, "server.sem");
            File.WriteAllText(semaphore, string.Empty);
            File.WriteAllText(m_storePath,
                "{\"registrations\":[" +
                "{\"serverUri\":\"urn:test:old\",\"serverType\":0,\"semaphoreFilePath\":\"" +
                semaphore.Replace("\\", "\\\\", StringComparison.Ordinal) +
                "\",\"hasMdnsConfiguration\":false}," +
                "{\"serverUri\":\"urn:test:notime\",\"serverType\":0,\"hasMdnsConfiguration\":false}]}");

            using RegisteredServerStore store = CreateStore();
            Assert.That(store.Snapshot().Single().ServerUri, Is.EqualTo("urn:test:old"));
            m_clock.Advance(TimeSpan.FromHours(1));
            store.Prune(m_clock.Now);
            Assert.That(store.Snapshot(), Has.Count.EqualTo(1));
        }

        [Description("Servers that refresh their registration every 30 seconds do not cause a write each time; an orderly stop saves the exact time.")]
        [Test]
        public async Task RefreshesAreNotSavedEachTimeAsync()
        {
            int writes = 0;
            byte[]? file = null;
            MemoryStream? staged = null;
            var fileSystem = new Mock<IFileSystem>(MockBehavior.Strict);
            fileSystem.Setup(f => f.Exists(m_storePath, false)).Returns(() => file != null);
            fileSystem.Setup(f => f.OpenRead(m_storePath)).Returns(() => new MemoryStream(file!));
            fileSystem.Setup(f => f.OpenWrite(m_storePath + ".tmp")).Returns(() => staged = new MemoryStream());
            fileSystem.Setup(f => f.Replace(m_storePath + ".tmp", m_storePath)).Callback(() =>
            {
                writes++;
                file = staged!.ToArray();
            });

            DateTime last = default;
            using (var store = new RegisteredServerStore(null, m_clock, fileSystem.Object, m_storePath))
            {
                // two servers for 9.5 minutes: 40 register calls.
                for (int ii = 0; ii < 20; ii++)
                {
                    await store.RegisterAsync(NewServer("urn:test:a", 0), null).ConfigureAwait(false);
                    await store.RegisterAsync(NewServer("urn:test:b", 1), null).ConfigureAwait(false);
                    store.Prune(m_clock.Now);
                    last = m_clock.Now;
                    m_clock.Advance(TimeSpan.FromSeconds(30));
                }
                // each saved time is less than a minute old, for at most one write per
                // 30 seconds.
                Assert.That(writes, Is.InRange(9, 20));

                // a change is saved at once.
                int before = writes;
                await store.RegisterAsync(NewServer("urn:test:c", 2), null).ConfigureAwait(false);
                Assert.That(writes, Is.EqualTo(before + 1));
                Assert.That(Encoding.UTF8.GetString(file!), Does.Contain("urn:test:c"));
            }

            using var restarted = new RegisteredServerStore(null, m_clock, fileSystem.Object, m_storePath);
            Assert.That(
                restarted.Snapshot().Where(e => e.ServerUri != "urn:test:c").Select(e => e.LastSeenUtc),
                Is.EqualTo(new[] { last, last }));
        }

#if NET8_0_OR_GREATER
        [Test]
        public async Task UnchangedRefreshDoesNotSerializeOtherRegistrationsAsync()
        {
            using RegisteredServerStore store = CreateStore();
            RegisteredServer small = NewServer("urn:test:small", 0);
            RegisteredServer large = NewServer("urn:test:large", 1);
            large.ProductUri = new string('x', 512 * 1024);
            await store.RegisterAsync(small, null).ConfigureAwait(false);
            await store.RegisterAsync(large, null).ConfigureAwait(false);
            await store.RegisterAsync(small, null).ConfigureAwait(false);

            long before = GC.GetAllocatedBytesForCurrentThread();
            await store.RegisterAsync(small, null).ConfigureAwait(false);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(allocated, Is.LessThan(128 * 1024));
        }
#endif

        [TestCase("product")]
        [TestCase("name")]
        [TestCase("locale")]
        [TestCase("type")]
        [TestCase("gateway")]
        [TestCase("url")]
        [TestCase("mdns-name")]
        [TestCase("capability")]
        [TestCase("mdns-configuration")]
        public async Task ChangedRefreshIsSavedImmediatelyAsync(string field)
        {
            using RegisteredServerStore store = CreateStore();
            RegisteredServer server = NewServer("urn:test:server", 0);
            var mdns = new MdnsDiscoveryConfiguration
            {
                MdnsServerName = "Original",
                ServerCapabilities = ["DA"]
            };
            await store.RegisterAsync(server, field == "mdns-configuration" ? null : mdns).ConfigureAwait(false);
            string original = File.ReadAllText(m_storePath);

            switch (field)
            {
                case "product":
                    server.ProductUri = "urn:test:changed";
                    break;
                case "name":
                    server.ServerNames =
                        [new LocalizedText("en-US", "Changed"), new LocalizedText("de-DE", "Der Server 0")];
                    break;
                case "locale":
                    server.ServerNames =
                        [new LocalizedText("fr-FR", "Server 0"), new LocalizedText("de-DE", "Der Server 0")];
                    break;
                case "type":
                    server.ServerType = ApplicationType.ClientAndServer;
                    break;
                case "gateway":
                    server.GatewayServerUri = "urn:test:changed";
                    break;
                case "url":
                    server.DiscoveryUrls = ["opc.tcp://localhost:49999"];
                    break;
                case "mdns-name":
                    mdns.MdnsServerName = "Changed";
                    break;
                case "capability":
                    mdns.ServerCapabilities = ["HD"];
                    break;
            }

            await store.RegisterAsync(server, mdns).ConfigureAwait(false);
            Assert.That(File.ReadAllText(m_storePath), Is.Not.EqualTo(original));
            using RegisteredServerStore restarted = CreateStore();
            RegistrationEntry saved = restarted.Snapshot().Single();
            Assert.That(saved.ProductUri, Is.EqualTo(server.ProductUri));
            Assert.That(saved.ServerNames.Select(n => (n.Locale, n.Text)),
                Is.EqualTo(server.ServerNames.ToArray()!.Select(n => (n.Locale, n.Text))));
            Assert.That(saved.ServerType, Is.EqualTo(server.ServerType));
            Assert.That(saved.GatewayServerUri, Is.EqualTo(server.GatewayServerUri));
            Assert.That(saved.DiscoveryUrls, Is.EqualTo(server.DiscoveryUrls.ToArray()));
            Assert.That(saved.HasMdnsConfiguration, Is.True);
            Assert.That(saved.MdnsServerName, Is.EqualTo(mdns.MdnsServerName));
            Assert.That(saved.ServerCapabilities, Is.EqualTo(mdns.ServerCapabilities.ToArray()));
        }

        [Description("Without a persistence path the store stays in memory only.")]
        [Test]
        public async Task StoreWithoutPathWritesNothingAsync()
        {
            var fileSystem = new Mock<IFileSystem>(MockBehavior.Strict);
            using (var store = new RegisteredServerStore(null, m_clock, fileSystem.Object))
            {
                await store.RegisterAsync(NewServer("urn:test:server", 0), null).ConfigureAwait(false);
                store.Prune(m_clock.Now);
                Assert.That(store.Snapshot(), Has.Count.EqualTo(1));
            }
            fileSystem.VerifyNoOtherCalls();
        }

        private RegisteredServerStore CreateStore()
        {
            return new RegisteredServerStore(null, m_clock, LocalFileSystem.Instance, m_storePath);
        }

        private static RegisteredServer NewServer(string uri, int index)
        {
            return new RegisteredServer
            {
                ServerUri = uri,
                ProductUri = "urn:test:product" + index,
                ServerNames = [new LocalizedText("en-US", "Server " + index), new LocalizedText("de-DE", "Der Server " + index)],
                ServerType = index % 2 == 0 ? ApplicationType.Server : ApplicationType.ClientAndServer,
                GatewayServerUri = "urn:test:gateway" + index,
                DiscoveryUrls = ["opc.tcp://localhost:4801" + index, "opc.tcp://localhost:4802" + index],
                IsOnline = true
            };
        }

        private static async Task RegisterServer2Async(RegistrationClient registration, RegisteredServer server)
        {
            RegisterServer2Response response = await registration.RegisterServer2Async(
                null,
                server,
                [
                    new ExtensionObject(new MdnsDiscoveryConfiguration
                    {
                        MdnsServerName = "Pseudo",
                        ServerCapabilities = ["DA"]
                    })
                ],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.ConfigurationResults.ToArray()!.All(StatusCode.IsGood), Is.True);
        }

        private static async Task<ApplicationDescription[]> FindServersAsync(
            RunningLds lds, ITelemetryContext telemetry)
        {
            using DiscoveryClient discovery = await DiscoveryClient.CreateAsync(
                lds.Url, EndpointConfiguration.Create(), telemetry).ConfigureAwait(false);
            FindServersResponse response = await discovery.FindServersAsync(
                null, lds.Url.ToString(), default, default, CancellationToken.None).ConfigureAwait(false);
            return response.Servers.ToArray()!;
        }

        private static async Task<(string[] Names, DateTimeUtc Reset)> FindServersOnNetworkAsync(
            RunningLds lds, ITelemetryContext telemetry)
        {
            using DiscoveryClient discovery = await DiscoveryClient.CreateAsync(
                lds.Url, EndpointConfiguration.Create(), telemetry).ConfigureAwait(false);
            (ArrayOf<ServerOnNetwork> servers, DateTimeUtc reset) = await discovery
                .FindServersOnNetworkAsync(0, 0, default, CancellationToken.None).ConfigureAwait(false);
            return ([.. servers.ToArray()!.Select(s => s.ServerName!).Distinct()], reset);
        }

        /// <summary>
        /// An LDS that listens until it is disposed. The store belongs to the test.
        /// </summary>
        private sealed class RunningLds : IAsyncDisposable
        {
            private RunningLds(ServerFixture<LdsServer> fixture)
            {
                m_fixture = fixture;
                ApplicationUri = fixture.Config.ApplicationUri!;
                Url = new Uri("opc.tcp://localhost:" + fixture.Port.ToString(CultureInfo.InvariantCulture));
            }

            public string ApplicationUri { get; }

            public Uri Url { get; }

            public static async Task<RunningLds> StartAsync(
                RegisteredServerStore store, string pkiRoot, bool multicast = false)
            {
                var fixture = new ServerFixture<LdsServer>(telemetry =>
                {
                    var server = new LdsServer(telemetry, store);
                    if (multicast)
                    {
                        server.MulticastFactory = _ => new OwnAnnouncement(store);
                    }
                    return server;
                })
                {
                    AutoAccept = true,
                    SecurityNone = true,
                    AllNodeManagers = false,
                    OperationLimits = false
                };
                await fixture.LoadConfigurationAsync(pkiRoot).ConfigureAwait(false);
                fixture.Config.ApplicationType = ApplicationType.DiscoveryServer;
                await fixture.StartAsync().ConfigureAwait(false);
                return new RunningLds(fixture);
            }

            public async ValueTask DisposeAsync()
            {
                await m_fixture.StopAsync().ConfigureAwait(false);
            }

            private readonly ServerFixture<LdsServer> m_fixture;
        }

        /// <summary>
        /// Stands in for mDNS: reports the announcement of the LDS-ME itself, which
        /// <see cref="MulticastDiscovery"/> receives over the network.
        /// </summary>
        private sealed class OwnAnnouncement : IMulticastDiscovery
        {
            public OwnAnnouncement(RegisteredServerStore store)
            {
                m_store = store;
            }

            public bool IsRunning { get; private set; }

            public Task StartAsync(
                string applicationUri,
                IList<string> discoveryUrls,
                IList<string> capabilities,
                CancellationToken cancellationToken = default)
            {
                foreach (string url in discoveryUrls)
                {
                    m_store.UpsertMulticastRecord(applicationUri, kLdsMeName, url, capabilities);
                }
                IsRunning = true;
                return Task.CompletedTask;
            }

            public Task StopAsync(CancellationToken cancellationToken = default)
            {
                IsRunning = false;
                return Task.CompletedTask;
            }

            public void Dispose()
            {
                IsRunning = false;
            }

            private readonly RegisteredServerStore m_store;
        }

        /// <summary>
        /// A clock that only the test moves.
        /// </summary>
        private sealed class TestClock : TimeProvider
        {
            public DateTime Now { get; private set; } = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

            public DateTime Advance(TimeSpan time)
            {
                return Now += time;
            }

            public override DateTimeOffset GetUtcNow()
            {
                return new DateTimeOffset(Now);
            }
        }

        private const string kLdsMeName = "LdsMe";
        private string m_directory = null!;
        private string m_storePath = null!;
        private TestClock m_clock = null!;
    }
}
