// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Lds.Server;

namespace Opc.Ua.Lds.Tests
{
    /// <summary>
    /// Part 4 §7.31: the LDS keeps registrations with a semaphore file in a
    /// persistent store that it reads when it starts.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("DiscoveryServices")]
    public sealed class SemaphorePersistenceTests
    {
        [SetUp]
        public void SetUp()
        {
            m_directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(m_directory);
            m_storePath = Path.Combine(m_directory, "lds", "registrations.json");
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(m_directory, true);
        }

        [Description("Register servers with a semaphore file, restart the LDS: the servers whose file still exists are listed, without registering again.")]
        [Test]
        [Property("Compliance", "Discovery Register | 016")]
        public async Task SemaphoreRegistrationsSurviveRestartAsync()
        {
            string kept = CreateSemaphore("kept.sem");
            string deleted = CreateSemaphore("deleted.sem");
            using (RegisteredServerStore store = CreateStore())
            {
                await store.RegisterAsync(NewServer("urn:test:kept", kept), new MdnsDiscoveryConfiguration
                {
                    MdnsServerName = "Kept",
                    ServerCapabilities = ["DA", "HD"]
                }).ConfigureAwait(false);
                await store.RegisterAsync(NewServer("urn:test:deleted", deleted), null).ConfigureAwait(false);
                await store.RegisterAsync(NewServer("urn:test:nosemaphore", null), null).ConfigureAwait(false);
                Assert.That(store.Snapshot(), Has.Count.EqualTo(3));
            }

            File.Delete(deleted);
            using (RegisteredServerStore restarted = CreateStore())
            {
                ApplicationDescription found = restarted
                    .Find(Array.Empty<string>(), Array.Empty<string>())
                    .Single();
                Assert.That(found.ApplicationUri, Is.EqualTo("urn:test:kept"));
                Assert.That(found.ProductUri, Is.EqualTo("urn:test:product"));
                Assert.That(found.ApplicationName, Is.EqualTo(new LocalizedText("en-US", "Test Server")));
                Assert.That(found.ApplicationType, Is.EqualTo(ApplicationType.ClientAndServer));
                Assert.That(found.GatewayServerUri, Is.EqualTo("urn:test:gateway"));
                Assert.That(found.DiscoveryUrls.ToArray()!.Single(), Is.EqualTo("opc.tcp://localhost:48010"));

                (IList<ServerOnNetwork> records, _) = restarted.ListOnNetwork(0, 0, Array.Empty<string>());
                Assert.That(records.Single().ServerName, Is.EqualTo("Kept"));
                Assert.That(string.Join(",", records.Single().ServerCapabilities.ToArray()!), Is.EqualTo("DA,HD"));

                // the registration still follows its semaphore file.
                File.Delete(kept);
                Assert.That(restarted.Find(Array.Empty<string>(), Array.Empty<string>()), Is.Empty);
                restarted.Prune(DateTime.UtcNow);
            }

            Assert.That(File.ReadAllText(m_storePath), Does.Not.Contain("urn:test:"),
                "registrations without their semaphore file are removed from the persistent store");
        }

        [Description("FindServersOnNetwork lists the same servers after a restart, also for an mDNS configuration without a name or capabilities.")]
        [TestCase("Name", "DA")]
        [TestCase("Name", null)]
        [TestCase(null, "DA")]
        [TestCase(null, null)]
        public async Task NetworkRecordsSurviveRestartAsync(string? name, string? capability)
        {
            string semaphore = CreateSemaphore("server.sem");
            string before;
            using (RegisteredServerStore store = CreateStore())
            {
                await store.RegisterAsync(NewServer("urn:test:server", semaphore), new MdnsDiscoveryConfiguration
                {
                    MdnsServerName = name,
                    ServerCapabilities = capability == null ? default : [capability]
                }).ConfigureAwait(false);
                before = DescribeNetworkRecords(store);
                Assert.That(before, Does.Contain(name ?? "Test Server"));
            }

            using RegisteredServerStore restarted = CreateStore();
            Assert.That(DescribeNetworkRecords(restarted), Is.EqualTo(before));
        }

        [Description("A registration without an mDNS configuration has no network record after a restart.")]
        [Test]
        public async Task PlainRegistrationHasNoNetworkRecordAfterRestartAsync()
        {
            using (RegisteredServerStore store = CreateStore())
            {
                await store.RegisterAsync(
                    NewServer("urn:test:server", CreateSemaphore("server.sem")), null).ConfigureAwait(false);
            }

            using RegisteredServerStore restarted = CreateStore();
            Assert.That(restarted.Snapshot(), Has.Count.EqualTo(1));
            Assert.That(restarted.SnapshotNetworkRecords(), Is.Empty);
        }

        [Description("The persistence path can be a file name in the current directory.")]
        [Test]
        public async Task PersistencePathWithoutDirectoryAsync()
        {
            string fileName = Path.GetRandomFileName();
            try
            {
                using (var store = new RegisteredServerStore(null, null, LocalFileSystem.Instance, fileName))
                {
                    await store.RegisterAsync(
                        NewServer("urn:test:server", CreateSemaphore("server.sem")), null).ConfigureAwait(false);
                }

                using var restarted = new RegisteredServerStore(null, null, LocalFileSystem.Instance, fileName);
                Assert.That(restarted.Snapshot(), Has.Count.EqualTo(1));
            }
            finally
            {
                File.Delete(fileName);
            }
        }

        [Description("A registration that no longer has an existing semaphore file is removed from the persistent store.")]
        [TestCase(true)]
        [TestCase(false)]
        public async Task ReplacedRegistrationIsRemovedFromPersistentStoreAsync(bool withoutSemaphore)
        {
            string semaphore = CreateSemaphore("server.sem");
            using RegisteredServerStore store = CreateStore();
            await store.RegisterAsync(NewServer("urn:test:server", semaphore), null).ConfigureAwait(false);
            Assert.That(File.ReadAllText(m_storePath), Does.Contain("urn:test:server"));

            File.Delete(semaphore);
            await store.RegisterAsync(
                NewServer("urn:test:server", withoutSemaphore ? null : semaphore), null).ConfigureAwait(false);

            Assert.That(File.ReadAllText(m_storePath), Does.Not.Contain("urn:test:server"));
            Assert.That(store.Snapshot(), Has.Count.EqualTo(withoutSemaphore ? 1 : 0));
        }

        [Description("Registrations without a semaphore file never create the persistent store.")]
        [Test]
        public async Task RegistrationWithoutSemaphoreIsNotPersistedAsync()
        {
            using RegisteredServerStore store = CreateStore();
            await store.RegisterAsync(NewServer("urn:test:server", null), null).ConfigureAwait(false);
            store.Prune(DateTime.UtcNow);

            Assert.That(File.Exists(m_storePath), Is.False);
        }

        [Description("An unreadable persistent store does not stop the LDS, new registrations are saved again.")]
        [TestCase("{ not json")]
        [TestCase("null")]
        [TestCase("{}")]
        [TestCase("{\"registrations\":[null,{},{\"serverUri\":\"urn:test:unsafe\",\"semaphoreFilePath\":\"//host/share/a.sem\"}]}")]
        public async Task InvalidPersistentStoreIsIgnoredAsync(string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(m_storePath)!);
            File.WriteAllText(m_storePath, content);
            string semaphore = CreateSemaphore("server.sem");

            using (RegisteredServerStore store = CreateStore())
            {
                Assert.That(store.Snapshot(), Is.Empty);
                await store.RegisterAsync(NewServer("urn:test:server", semaphore), null).ConfigureAwait(false);
            }

            using RegisteredServerStore restarted = CreateStore();
            Assert.That(restarted.Snapshot().Single().ServerUri, Is.EqualTo("urn:test:server"));
        }

        [Description("A failed save does not fail the registration and is retried; an unchanged registration is not saved again.")]
        [Test]
        public async Task FailedSaveIsRetriedAndUnchangedStateIsNotSavedAsync()
        {
            string semaphore = Path.GetFullPath("server.sem");
            bool fail = true;
            byte[]? saved = null;
            var fileSystem = new Mock<IFileSystem>(MockBehavior.Strict);
            fileSystem.Setup(f => f.Exists(semaphore, false)).Returns(true);
            fileSystem.Setup(f => f.Exists(m_storePath, false)).Returns(false);
            var staged = new MemoryStream();
            fileSystem.Setup(f => f.OpenWrite(m_storePath + ".tmp"))
                .Returns(() => fail ? throw new IOException("disk full") : staged);
            fileSystem.Setup(f => f.Replace(m_storePath + ".tmp", m_storePath))
                .Callback(() => saved = staged.ToArray());
            using var store = new RegisteredServerStore(null, null, fileSystem.Object, m_storePath);

            RegisteredServer server = NewServer("urn:test:server", semaphore);
            Assert.That(await store.RegisterAsync(server, null).ConfigureAwait(false), Is.Not.Null);
            Assert.That(saved, Is.Null);

            fail = false;
            store.Prune(DateTime.UtcNow);
            Assert.That(Encoding.UTF8.GetString(saved!), Does.Contain("urn:test:server"));

            await store.RegisterAsync(server, null).ConfigureAwait(false);
            store.Prune(DateTime.UtcNow);
            fileSystem.Verify(f => f.Replace(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        }

        [Description("The hosted LDS restores the registrations; the default store is in the PKI root.")]
        [TestCase(true)]
        [TestCase(false)]
        public async Task HostedStoreRestoresRegistrationsAsync(bool explicitPath)
        {
            string semaphore = CreateSemaphore("server.sem");
            string expectedPath = explicitPath ? m_storePath : Path.Combine(m_directory, "pki", "registrations.json");
            using (ServiceProvider provider = CreateHost(explicitPath))
            {
                await provider.GetRequiredService<IRegisteredServerStore>()
                    .RegisterAsync(NewServer("urn:test:server", semaphore), null).ConfigureAwait(false);
            }
            Assert.That(File.Exists(expectedPath), Is.True);

            using ServiceProvider restarted = CreateHost(explicitPath);
            Assert.That(
                restarted.GetRequiredService<IRegisteredServerStore>().Snapshot().Single().ServerUri,
                Is.EqualTo("urn:test:server"));
        }

        [Test]
        public void PersistencePathIsRequired()
        {
            Assert.That(
                () => new RegisteredServerStore(null, null, LocalFileSystem.Instance, string.Empty),
                Throws.ArgumentException);
        }

        private ServiceProvider CreateHost(bool explicitPath)
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddLdsServer(options =>
            {
                options.ApplicationUri = "urn:test:lds";
                options.ProductUri = "urn:test:product";
                options.PkiRoot = Path.Combine(m_directory, "pki");
                if (explicitPath)
                {
                    options.RegistrationStorePath = m_storePath;
                }
            });
            return services.BuildServiceProvider();
        }

        private RegisteredServerStore CreateStore()
        {
            return new RegisteredServerStore(null, null, LocalFileSystem.Instance, m_storePath);
        }

        private static string DescribeNetworkRecords(RegisteredServerStore store)
        {
            return string.Join(";", store.SnapshotNetworkRecords().Select(r =>
                $"{r.ServerUri}|{r.ServerName}|{r.DiscoveryUrl}|{string.Join(",", r.ServerCapabilities)}"));
        }

        private string CreateSemaphore(string name)
        {
            string path = Path.GetFullPath(Path.Combine(m_directory, name));
            File.WriteAllText(path, string.Empty);
            return path;
        }

        private static RegisteredServer NewServer(string uri, string? semaphoreFilePath)
        {
            return new RegisteredServer
            {
                ServerUri = uri,
                ProductUri = "urn:test:product",
                ServerNames = [new LocalizedText("en-US", "Test Server")],
                ServerType = ApplicationType.ClientAndServer,
                GatewayServerUri = "urn:test:gateway",
                DiscoveryUrls = ["opc.tcp://localhost:48010"],
                SemaphoreFilePath = semaphoreFilePath,
                IsOnline = true
            };
        }

        private string m_directory = null!;
        private string m_storePath = null!;
    }
}
